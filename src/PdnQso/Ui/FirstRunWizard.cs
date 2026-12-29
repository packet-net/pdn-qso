using System.Globalization;
using M0LTE.Flex;
using Packet.SoundModem.Modems;
using PdnQso.Config;
using PdnQso.Link.Devices;
using PdnQso.Link.Mhi;
using PdnQso.Link.OfdmFm;
using PdnQso.Link.Tait;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace PdnQso.Ui;

/// <summary>
/// What happens on a first run with no config: which radio, who you are, which mode, and where
/// in the audio passband.
/// </summary>
/// <remarks>
/// <para>
/// Four questions in the order design.md section 6 puts them, each one showing what this
/// machine actually has rather than asking somebody to know a grammar: the sound cards the
/// kernel lists, the FlexRadio that answers a discovery broadcast, the modes the catalogue
/// holds. Anything not in a list can still be typed, because the radio is quite often on
/// another machine.
/// </para>
/// <para>
/// Backing out of any question abandons the whole thing and writes nothing, which is what a
/// first run should do: a half-written config is worse than none, because none is a state this
/// program knows how to recover from.
/// </para>
/// </remarks>
public static class FirstRunWizard
{
    /// <summary>How long to wait for a FlexRadio to answer a discovery broadcast.</summary>
    public static readonly TimeSpan FlexDiscoveryTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Asks the four questions and returns the config, or null if it was backed out of.
    /// </summary>
    /// <param name="app">The application instance.</param>
    /// <param name="defaults">What to start each answer at.</param>
    public static QsoConfig? Run(IApplication app, QsoConfig? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        QsoConfig config = defaults ?? new QsoConfig();

        string? device = AskDevice(app, config.Device);
        if (device is null)
        {
            return null;
        }

        config = config with { Device = device };

        string? callsign = ChoiceDialog.Show(
            app,
            "Callsign",
            "Your callsign. It goes in every frame this station sends.",
            [],
            config.Callsign,
            "CALL or CALL-SSID, e.g. M0LTE or M0LTE-7.");
        if (callsign is null)
        {
            return null;
        }

        config = config with { Callsign = callsign.Trim().ToUpperInvariant() };

        // A Tait radio runs its own modems and nothing else, and nothing else runs them.
        bool tait = DeviceString.TryParse(config.Device, out DeviceString? parsed, out _)
            && parsed is TaitDeviceString;
        bool host = DeviceString.TryParse(config.Device, out parsed, out _)
            && parsed is MhiDeviceString;
        string? mode = ChoiceDialog.Show(
            app,
            "Mode",
            tait
                ? "The radio's own modem. Both ends have to be on the same one."
                : host
                    ? "The MHI modem's over-air mode. Both ends have to be on the same one."
                    : "The modem. Both ends have to be on the same one.",
            ModeChoices(config.Device),
            tait && !TaitModes.IsTait(config.Mode) ? TaitModes.Ffsk : config.Mode);
        if (mode is null)
        {
            return null;
        }

        config = config with { Mode = mode.Trim() };

        if (!host && ModemCatalog.IsKnown(config.Mode) && ModemCatalog.AcceptsCentreFrequency(config.Mode))
        {
            double suggested =
                ModemCatalog.DefaultCentreFrequencyFor(config.Mode) ?? 1500;
            string? centre = ChoiceDialog.Show(
                app,
                "Audio centre",
                $"Where {config.Mode} sits in the audio passband, in Hz.",
                [
                    new Choice(
                        Hz("The mode's own default", suggested),
                        suggested.ToString("0", CultureInfo.InvariantCulture)),
                    new Choice(Hz("Low in the passband", 700), "700"),
                    new Choice(Hz("Mid passband", 1500), "1500"),
                    new Choice(Hz("High in the passband", 2200), "2200"),
                ],
                suggested.ToString("0", CultureInfo.InvariantCulture),
                "Both ends have to agree. Leave the default unless you have a reason.");
            if (centre is null)
            {
                return null;
            }

            config = double.TryParse(
                centre, NumberStyles.Float, CultureInfo.InvariantCulture, out double hz)
                ? config with { AudioCentreHz = hz }
                : config;
        }
        else
        {
            // A mode whose centre its specification fixes has nothing to ask about, and
            // offering the question anyway would invite an answer that gets refused on save.
            config = config with { AudioCentreHz = null };
        }

        if (DeviceString.TryParse(config.Device, out parsed, out _)
            && parsed is FlexDeviceString or UberSdrDeviceString)
        {
            double rfHz;
            while (true)
            {
                string? rf = ChoiceDialog.Show(
                    app,
                    "RF frequency",
                    "Where the modem's audio centre is to land, in Hz (e.g. 145725000 for a 2 m FM channel).",
                    [],
                    config.RfFrequencyHz is double current
                        ? current.ToString("0", CultureInfo.InvariantCulture)
                        : "",
                    "Frequency in Hz. A FlexRadio tunes its dial from this and an UberSDR listens here.");
                if (rf is null)
                {
                    return null;
                }

                if (TryParseRfFrequency(rf, out rfHz))
                {
                    break;
                }

                MessageBox.ErrorQuery(
                    app, "RF frequency", "Enter a positive frequency in Hz, e.g. 145725000.", "OK");
            }

            config = config with { RfFrequencyHz = rfHz };
        }

        IReadOnlyList<string> problems = config.Validate();
        if (problems.Count > 0)
        {
            MessageBox.ErrorQuery(
                app, "Settings", string.Join("\n", problems) + "\n\nOpen the settings and fix it.", "OK");
        }

        return config;
    }

    /// <summary>Parses a positive finite RF frequency in Hz; false with <paramref name="hz"/> 0
    /// when the text is not one.</summary>
    public static bool TryParseRfFrequency(string? text, out double hz)
    {
        if (double.TryParse(
                text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out hz)
            && double.IsFinite(hz) && hz > 0)
        {
            return true;
        }

        hz = 0;
        return false;
    }

    /// <summary>The mode choices offered for <paramref name="device"/>.</summary>
    public static IReadOnlyList<Choice> ModeChoices(string device)
    {
        ArgumentNullException.ThrowIfNull(device);
        DeviceString? parsed = DeviceString.TryParse(device, out DeviceString? found, out _) ? found : null;
        if (parsed is TaitDeviceString)
        {
            return [.. TaitModes.All.Select(m => new Choice($"{m,-22} {TaitModes.Describe(m)}", m))];
        }

        if (parsed is MhiDeviceString)
        {
            return [.. ModemCatalog.AllModes.Select(m => new Choice(ModeLabel(m), m))];
        }

        var choices = new List<Choice>(ModemCatalog.AllModes.Count + 1);
        foreach (string mode in ModemCatalog.AllModes)
        {
            choices.Add(new Choice(ModeLabel(mode), mode));
        }

        if (!ModemCatalog.IsKnown(OfdmFmStation.ModeName))
        {
            choices.Add(new Choice(ModeLabel(OfdmFmStation.ModeName), OfdmFmStation.ModeName));
        }

        return choices;
    }

    /// <summary>The picker line for one mode: its name and DSP rate.</summary>
    public static string ModeLabel(string mode) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{mode,-22} {RateFor(mode)} Hz");

    /// <summary>The DSP rate shown for <paramref name="mode"/>.</summary>
    public static int RateFor(string mode) =>
        OfdmFmStation.IsMode(mode) ? OfdmFmStation.SampleRate : ModemCatalog.DspRateFor(mode);

    private static string Hz(string label, double hz) =>
        string.Create(CultureInfo.InvariantCulture, $"{label} ({hz:0} Hz)");

    private static string? AskDevice(IApplication app, string initial)
    {
        var choices = new List<Choice>();

        foreach (AlsaCard card in AlsaCards.List())
        {
            choices.Add(new Choice($"Sound card {card}", card.DeviceString));
        }

        if (Discover() is FlexRadioInfo flex)
        {
            string label = string.IsNullOrWhiteSpace(flex.Name) ? flex.Model : flex.Name;
            choices.Add(new Choice($"FlexRadio {label} at {flex.Ip}", $"flex:{flex.Ip}"));
        }

        choices.Add(new Choice(
            "FlexRadio - find it when the station starts", "flex:discover"));
        choices.Add(new Choice(
            "UberSDR web receiver (receive only) - put the host in the field below",
            "ubersdr:"));
        choices.Add(new Choice(
            "A pipe pair, for two copies of this tool on one machine",
            "pipe:/tmp/pdn-qso-a,/tmp/pdn-qso-b,48000"));
        choices.Add(new Choice(
            "Tait TM8100/TM8200, its own modem - put its serial port in the field below",
            "tait:/dev/ttyUSB0"));
        choices.Add(new Choice(
            "MHI modem over serial - put its serial port in the field below",
            "mhi:/dev/ttyACM0"));

        return ChoiceDialog.Show(
            app,
            "Device",
            choices.Count > 4
                ? "The radio. What this machine has is listed; anything else can be typed."
                : "No sound cards found on this machine. Type the device, or pick one of these.",
            choices,
            initial,
            "An ALSA card, flex:<radio>[:slice][@station], ubersdr:<instance>, pipe:<in>,<out>[,<rate>], "
            + "tait:<port>[,<baud>], or mhi:<port>[,<baud>].");
    }

    /// <summary>
    /// One discovery broadcast, for the list. A radio that does not answer in a few seconds is
    /// not an error - <c>flex:discover</c> looks again when the station starts, and it may
    /// simply be on a network segment broadcasts do not cross.
    /// </summary>
    private static FlexRadioInfo? Discover()
    {
        try
        {
            using var timeout = new CancellationTokenSource(FlexDiscoveryTimeout + TimeSpan.FromSeconds(2));
            return FlexDiscovery
                .DiscoverAsync(null, FlexDiscoveryTimeout, timeout.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }
}
