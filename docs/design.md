# pdn-qso - design

Binding on layout, protocol and conventions. Written 2026-08-21 from [plan.md](plan.md) and Tom's decisions: name `pdn-qso`; power control on every transmit-capable device (Flex through `rfpower` with the radio's watts read back, CM108 and any ALSA card through the card's playback mixer volume); Monitor is a pane that is always on screen, not a mode; Monitor writes the daemon's frame-log format; the ARQ may step the MS110D waveform down or up; licence AGPL-3.0-or-later; built with sub-agents.

## 1. Projects

- **`src/PdnQso.Link`** (class library, AGPL-3.0-or-later, net10.0): everything that is not a screen. Depends on the `pdn-soundmodem` NuGet package (0.39.0 or later) for `IModem`, `ModemCatalog`, `ModemOptions`, `FrameQuality`, `IHardwareControllable`, and for the OFDM-FM station host, on `Packet.Ax25.Radio.Tait` and `M0LTE.Tait.Ccdi` for the Tait radios, and on `Packet.ModemHost` for serial MHI modems and OFDM-FM. Contains: the link frame codec, the chat ARQ, the LT fountain coder and the file transfer protocol, the perf stream and ping-pong, the frame-log writer, the station core (one modem, one device, DCD-respecting transmit queue, ident), the Tait, MHI and OFDM-FM stations, and the device factory.
- **`src/PdnQso`** (console app): Terminal.Gui 2.4.x UI over `PdnQso.Link`. First-run wizard, settings dialog, one view per mode, status bar, log pane. Published self-contained for linux-x64 / linux-arm64 / linux-arm.
- **`tests/PdnQso.Tests`**: xunit v3 + AwesomeAssertions. Hermetic: two `Station`s joined by an in-process `AudioLink` (a pair of sample queues with optional white noise at a stated SNR in a 3 kHz bandwidth, optional fractional delay, optional dropout windows) so every protocol claim is pinned without a radio. The pdn-soundmodem test project's Watterson rig is not in the package; this repo's own `AudioLink` is simpler on purpose.

## 2. The library API this sits on (read, do not copy)

From `/home/tf/pdn-soundmodem/src/Packet.SoundModem/`:
- `Modems/IModem.cs`, `Modems/ModemCatalog.cs`, `Modems/ModemOptions` (centre frequency, plain-IL2P acceptance), `Modems/IHardwareControllable.cs` (MS110D's `TrySetHardware` - waveform 0-8/13 plus interleaver; the ARQ's step-down/up lever), `FrameQuality` (SNR, carrier offset, erased bytes, chased bits, monitor-only flag).
- `Audio/AlsaPcm.cs`, `Channel/AlsaAudioInput.cs`, `Channel/AlsaAudioOutput.cs`, `Channel/Cm108Ptt.cs`, `Channel/SerialPtt.cs`, `IPttControl`, `Channel/SoundModemChannel.cs`, `Channel/BurstSnrMonitor.cs`, `Modems/EnergyBusyDetector.cs`, `Modems/PacketDcd.cs`.
- `FlexRadio/FlexDevice.cs` (`FlexDevice`, `FlexRuntime`, `FlexTuning`) and `M0LTE.Flex` for power (`rfpower`, the 15 W station ceiling applies on Tom's rig; the UI shows watts read back from the radio, never only the setting).
- `UberSdr/UberSdrDevice.cs`, `UberSdr/UberSdrAudioInput.cs` (receive only; the station refuses to transmit on it).
- `Ident/StationIdentifier.cs`, `Ident/MorseGenerator.cs`.
- From the daemon (reference only, reimplement): `src/Packet.SoundModem.Daemon/FrameLog.cs` (the frame-log line format Monitor must write, field for field, so `sm-ota` and the survey tooling can read it), `PipeAudio.cs` (the `pipe:` device: two named pipes at a sample rate), and the device-string parsing in `Program.cs` (`alsa:`/`default`, `flex:<radio>[:slice][@station]`, `ubersdr:<instance>`, `pipe:<in>,<out>,<rate>`).

## 3. The link protocol

Every frame the tool sends is an **AX.25 UI frame** (destination `QSO`, source = the station callsign with SSID, PID 0xF0) so that monitors, nodes and the daemon's frame log see well-formed traffic. The information field starts with a two-byte header:

```
byte 0   type: 0x01 CHAT, 0x02 CHAT-ACK, 0x10 FILE-OFFER, 0x11 FILE-SYMBOL, 0x12 FILE-STATUS,
               0x13 FILE-DONE, 0x20 PERF-STREAM, 0x21 PERF-PING, 0x22 PERF-PONG, 0x7F HELLO
byte 1   session id (random per conversation / transfer / run), then type-specific fields
```

- **Chat**: `seq(1)` + UTF-8 text. Stop-and-wait: send, wait `ackTimeout` (derived from the mode's frame time plus a fixed margin), retry up to `maxRetries` with a backoff that waits for DCD clear plus a random slot. `CHAT-ACK` carries the seq. The UI shows sent / delivered / failed per line. **Waveform step-down/up**: when the modem is MS110D and two consecutive retries fail, the station asks the modem to step to the next more robust waveform (8 -> 7 -> 6 -> 5 -> 4 -> 2) and tells the correspondent in the next frame's header flag; after `stepUpAfter` consecutive clean deliveries it steps back up one. The correspondent's receiver is autobaud, so nothing is negotiated.
- **File**: `FILE-OFFER` (file id, name, size, block size K, CRC-32 of the file); `FILE-SYMBOL` (symbol index, then the LT-coded payload; the receiver regenerates the degree and neighbour set from the index with the agreed PRNG seed); `FILE-STATUS` from the receiver every `statusInterval` (decoded n of K); `FILE-DONE` when decoded and the CRC matches. The sender emits the K source symbols first (systematic), then repair symbols until DONE or a patience limit. Block size is the mode's payload capacity minus the header. The receiver goes on repeating its DONE whenever it hears the sender again, and stops only when it has heard nothing from it for a whole patience (or when somebody offers it another file): a DONE the channel eats leaves the sender pouring symbols at a station that has finished, and what the repeat has to cover is a number of the sender's turns rather than a fixed number of seconds. That was issue #11, and the measurement behind the rule is the ladder in `DoneLingerLadderTests`. **Every answer the receiver makes - its status and its DONE alike, the first one as much as any repeat - waits for the channel to have been quiet for `quietBeforeAnswering` first.** On a half-duplex link the only quiet there is is the gap the sender leaves to listen in, so waiting for quiet is waiting for the gap; answering the instant there is something to say means answering into the sender's own transmission, where neither station hears a word of the other's. That was issue #8, the ladder is `DoneCollisionLadderTests`, and the hold is free because a sender that is transmitting could not have heard the answer any sooner anyway. It gives up after one whole turn of the sender - a status interval of pouring and a listening gap - so a channel somebody else is sitting on cannot silence the receiver altogether.
- **Perf**: `PERF-STREAM` frames of a fixed size with a running sequence and a timestamp; the receiver counts and reports. `PERF-PING`/`PONG` through the chat ARQ for round-trip time. The numbers pane shows sent, heard, delivered, frame error rate, goodput (payload bytes per second of air time, air time from the modem's own burst length), mean / worst / last SNR, RTT mean / worst, mode, centre, device; `Export` writes a CSV row and a text summary.
- **HELLO**: on start and on demand, so the other side's callsign appears in the status bar.

## 4. The fountain code

LT codes (Luby 2002) with the robust soliton distribution (MacKay's exposition, parameters c and delta exposed as settings with sane defaults), a systematic first pass, XOR combining, and a peeling decoder that keeps undecodable symbols until a new one releases them. `PdnQso.Link.Fountain` is a pure unit with no I/O: tests pin decode completion against the predicted overhead at several K, and that a corrupted symbol (the CRC catches it at the modem layer, so it is simply absent) only delays completion.

## 4a. Power

One `IPowerControl` in the station, implemented per device: **Flex** sets `rfpower` through `M0LTE.Flex` and reads the forward-power meter back, so the UI shows "set 10 W, reading 9.6 W"; **ALSA/CM108** sets the playback mixer volume of the selected card (the simple mixer API of libasound through a small P/Invoke, or `amixer` if that proves simpler - either way the control name and card are discovered, not assumed, and the UI shows the percentage and dB the mixer reports); **UberSDR** has none. Perf's ladder runs step power through this interface. The station ceiling on Tom's Flex (15 W) is honoured by refusing settings above what the radio reports as its maximum, never by clamping silently.

## 5. The station core

`Station` owns one device (input + output + PTT, or input only for UberSDR), one `IModem`, the busy detector, the transmit queue (one frame at a time, DCD-respecting, TX delay from settings, ident per the library's `StationIdentifier` rules), and the frame-log writer. Everything above it talks in link frames; everything below it is the library. Receive is always on; the modem is autobaud where the waveform allows.

### 5a. A Tait radio is a station without a soundmodem

A Tait TM8100/TM8200 has two modems of its own, and on a `tait:<port>[,<baud>]` device the station is a `TaitStation` (`src/PdnQso.Link/Tait/`) over one of them instead of a `Station` over audio. It honours the same `IStation` contract, so chat, file and perf run unchanged; what it cannot offer it says so: `Modem` is null (`IStation.Modem` is nullable for this), power is `NoPowerControl`, and there is no Morse ident because every frame carries the callsign as its AX.25 source. Received frames carry a `FrameQuality` with the mode and length and nothing else, since the radio reports no SNR for data.

The radio work is the packages', never reimplemented here:

- **`tait-ffsk`** is `TaitFfskLink` over packet.net's `TaitTransparentTransport` (`Packet.Ax25.Radio.Tait`): Transparent mode, SLIP framing, stale-Transparent recovery on open and the `+++` escape on close. A send is `SendAwaitingCompletionAsync`, which waits out the transport's model of the air time, so a send ends when the frame is off the air and the chat ARQ's patience, which it measures from how long a send took, stays honest. No carrier sense: the control channel is the byte pipe.
- **`tait-sdm`** is `TaitSdmLink` over `M0LTE.Tait.Ccdi`'s binary SDM. The radio stays in Command mode, so PROGRESS carrier sense works and the station waits out a busy channel. The radio answers a send before it is on air, so the link waits out its own air-time estimate after. Frames go to a configurable eight-character data identity, all wildcards by default; delivery receipts are ignored, because this tool's protocols acknowledge what they need to and a wildcard send gets none.

The one piece of SDM handling that is this repo's own is `SdmFrameCodec`, because the driver refuses four byte values in a binary SDM (CR, LF, XON, XOFF) that an AX.25 frame can contain. Every byte is XORed with a key chosen from the 252 legal values to leave the fewest bytes on a refused value or the escape byte, and those few are escaped. Each frame byte rules out at most five keys, so the best key leaves at most 5n/252 escapes: a 125-byte frame is at most 128 bytes on air, the SDM limit, whatever it contains. `QsoConfig` cuts the chat line and file block to fit on `tait-sdm`; anything else too big is refused by the station with the limit in the message.

### 5b. An MHI modem is a station over Packet.ModemHost

On an `mhi:<port>[,<baud>]` device the station is a `MhiStation`
(`src/PdnQso.Link/Mhi/`) over a `MhiModem`. The mode is the modem's over-air mode under its normal pdn-soundmodem name; the Modem Host Interface (MHI) is the transport, not a mode of its own. `IStation.Modem` is null, power is `NoPowerControl`, and there is no Morse ident (the modem keys itself and every frame carries the callsign as its AX.25 source).

- **Wire client.** `MhiModem` speaks the draft serial MHI encoding currently implemented by the NinoTNC native host firmware: COBS framed messages with CRC-16/X.25, `HELLO`/`HELLO_ACK` feature negotiation, stop-and-wait reliable requests and modem events, a lease heartbeat, and the mandatory lifetime sequence (`Dropped(LinkClosed)` for waiting datagrams, then `Closed`). It implements `Packet.ModemHost.IPacketModem` and `IModemLifetime`, so pdn-qso consumes it through the same contract as packet.net's other modem host adapters. The driver queries the optional metadata extension for the mode name and bit rate; the 512-byte frame limit is enforced by the station.
- **Station.** Whole AX.25 frames go out as protocol 0 datagrams with the AX.25 source and destination as opaque `LinkAddress` values, and received datagrams return as raw frames with the frame quality the contract reports. Channel busy comes from `ChannelBusy`, exact transmit completion from `Transmitted`, and a dropped or closed link faults a waiting send. Frames are never sent into a busy channel: the station waits for clear, as the audio and Tait stations do.
- **Testing.** `MhiWireTests` pin the framing, CRC, COBS, address and request encodings; `MhiStationTests` drive a fake `IPacketModem` with the virtual clock; `MhiModemTests` drive the full driver over an in-memory peer that speaks the firmware side of the protocol, including close lifetime.

### 5c. OFDM-FM is a station over the embedded soundmodem channel

On a radio with audio and `--mode ofdm-fm`, the station is an `OfdmFmStation`
(`src/PdnQso.Link/OfdmFm/`) rather than a `Station` over an `IModem`. OFDM-FM is a whole station
of its own in pdn-soundmodem: it owns channel access, names its rates in each burst, adapts them
per peer, addresses datagrams itself and identifies in band. The host side is `OfdmFmStationHost`
over a `SoundModemChannel` fixed at 48000 Hz, and this station talks to it through
`Packet.ModemHost.IPacketModem`, not through the soundmodem modem catalogue.

- **Audio.** The device is built by `DeviceFactory` at 48000 Hz as usual, but its channel
  transmitter loop is driven directly: `IChannelAudioDevice.RunTransmitterAsync` wraps the
  device's output gain and PTT lamp around `SoundModemChannel.RunTransmitterAsync`. Received
  blocks go straight to `SoundModemChannel.ProcessReceive`. A monitor-only wrapper hides that
  interface, so a locked-out session cannot start the loop.
- **Frames and addressing.** Whole AX.25 UI frames still go out as protocol 0 datagrams and the
  outer frame stays addressed to `QSO`, so Monitor, a node or the daemon's frame log sees the same
  well-formed traffic. The link-layer datagram address is separate: a configured **Correspondent**
  is used from the first frame, otherwise the station sends to everyone until it hears a pdn-qso
  frame from another station and then addresses that peer unicast. Sending to everyone would
  otherwise pin every burst to the first-contact (slowest) format.
- **Size and identity.** The station advertises the 331-byte whole-frame ceiling of one
  first-contact burst (`IStationFrameLimit`); `QsoConfig` cuts chat lines and file blocks to fit
  it, and Perf validates and clamps its payload against the same limit. The licence callsign is sent to `SetIdentity` without its SSID; the
  in-band identification time is kept under `~/.local/share/pdn-qso/ofdm-fm/`. The host
  identifies in band, not in pdn-qso's Morse ident loop, so the Ident settings do not apply.
  The occupied-bandwidth cap is the dialog's OFDM-FM bandwidth in kHz, 11 by default and 0 for no
  cap. There is no audio centre: OFDM-FM places its own tones in the FM audio band.
- **Reports.** `IStation.Modem` is null, as on Tait and MHI, so the MS110D ladder is disabled.
  `IAirTimeSource` estimates Perf's air time from the last rate the modem reported, falling back
  to the first-contact rate before the first burst, because the real rate is chosen per burst.
  Received frames carry no SNR: the host's quality figure is not on the band-tracker scale.
  `Busy` is the carrier source, the host's channel-busy indication or an open receive bracket,
  not our own keyup, so the DCD lamp and the file receiver's quiet wait still work.
- **Diagnostics.** The host's trace and link-state events go to `OfdmFmDiagnostics`: Flow lines
  always reach the log pane, Detail lines are token-bucketed (12/s, burst 60) with one suppressed
  summary line, and link states name the peer, rate each way, room per burst, knowledge and path
  state. The library is asked for `TraceLevel.Detail`.
- **Carrier sense.** `CarrierSenseSettings` selects audio FM squelch shape (the default for
  OFDM-FM's 48 kHz channel, and the modem's own detectors for the catalogue modes) or a Tait
  TM8100/TM8200 CCDI control port. `RadioCarrier` opens the port, enables PROGRESS messages, polls
  RSSI and exposes `IChannelBusySource`/`IBusyReadingSource`; any open failure, refused/lost
  PROGRESS, faulted link or failing RSSI falls open to the audio fallback with a logged reason and
  a `CarrierSenseStatus.Problem`. `ICarrierSenseFeature` lets the status bar show `AUDIO` or
  `RADIO` beside the DCD lamp, with the radio's RSSI, and main logs source changes and failures.
- **Local listening.** `Station` and `OfdmFmStation` implement `IReceiveAudioFeature`, raising
  received blocks only while not transmitting. F7 creates an `RxAudioMonitor` over
  `AlsaAudioOutput("default", rate)` with a bounded ring buffer and software volume from
  `QsoConfig.RxMonitorDb` (clamped -40 to 0 dB), muted while transmitting and stopped on station
  change or dispose.

## 6. The UI

Terminal.Gui 2.4.x. Layout: a status bar (device, mode, centre, power, PTT and DCD lamps, last SNR, correspondent); the **Monitor pane, always on screen** (every frame heard, scrolling, with callsigns, modem, SNR, offset and quality - full height when no activity is selected, a lower pane otherwise); a main pane for the active activity (Chat, File, Perf); F-keys for switching activity and for the settings dialog. Settings (all in the dialog, persisted to `~/.config/pdn-qso/config.json`): device string, callsign, correspondent, modem mode, audio centre, RF frequency, TX delay ms, audio in/out gain, power (watts on Flex with the read-back beside it; mixer percentage on a sound card), ident interval and callsign, ARQ timeouts and retries, fountain c/delta, frame-log path, OFDM-FM's occupied-bandwidth cap in kHz (11 by default, 0 for no cap), carrier-sense source (`audio` or `tait:PORT[,BAUD[,RSSI_DBM]]`) and RX listen volume in dB. First run, with no config: a wizard that lists ALSA cards, discovers Flex radios, or takes an UberSDR host, then the callsign, then the mode.

### 6a. What phase A2 added to this list

Built and found missing while building it. Recorded here because this document is binding and a
settings list that does not start a station is not much of a specification.

- **RF frequency.** The list above has an audio centre and no dial. A Flex is told where to tune
  and an UberSDR cannot guess, so there is one more setting: the RF frequency the modem's audio
  centre is to land on. The dial follows from it and the sideband
  (`PdnQso.Link.Devices.DialFrequency`), and a sound card ignores it because the rig's own VFO
  decides. It is also what the frame log's `rf_hz` column gets.
- **Which PTT line, and where.** "A sound card with a CM108 PTT widget" is four settings once it
  is real: none / cm108 / serial, the device node, the CM108 GPIO pin, and RTS or DTR. The
  library keys all of them; nothing here can guess which one is wired.
- **Capture rate.** The modes run at 12 or 48 kHz and plenty of cards will not open 12 kHz at all,
  so the card runs at its own rate and the adapter resamples by a whole number, exactly as
  pdn-soundmodem's daemon does. 48000 works for every mode this tool has, and is the default.
- **Sideband, DAX channel, antenna, UberSDR mode and password**, for the same reason: a device
  string names a radio and not how to talk to it.

### 6b. The activity seam

The main window owns the layout, the Monitor pane, the status bar and the station. An activity
owns one view and the conversation it is having over the station it was handed:

```csharp
public interface IActivityView
{
    string Title { get; }                 // the tab name: Chat, File, Perf
    Terminal.Gui.ViewBase.View View { get; }
    void Attach(IStation station);        // called again on every station restart
}
```

Two things it obliges an activity to get right. `Attach` is called more than once - changing the
device, the mode or the audio centre restarts the station - so an activity has to drop whatever
it held from the previous one rather than keep talking to a station that has gone. And a
station's frame events arrive on the capture thread, so anything touching a view goes through
`IApplication.Invoke` first.

The Monitor pane shows every frame **heard and sent**. `IStation.FrameTransmitted` raises the
decoded link frame and the raw bytes after the transmitter has dropped, and the pane renders it
with the line formatter's `outgoing` flag, so an operator on a link where nothing is coming back
can still see their own traffic go out. (This was the A2 limitation; it is lifted.)

An activity is also told when it comes on screen, which is not the same occasion as `Attach`:

```csharp
void Shown();     // put the cursor where the operator is about to type
```

`Attach` is about the station and fires on a restart; `Shown` is about the screen and fires on
every F-key. It has to be separate because a view that is not visible cannot take focus, so an
activity that focuses its own input as it is built focuses nothing. The same applies one level
up: in Terminal.Gui a view whose container cannot be focused is unreachable from the keyboard
however focusable it is itself, so the panes and each activity's root view set `CanFocus`.

### 6b2. Headless runs

`--respond`, `--listen`, `--ping`, `--chat` and `--stream` run without Terminal.Gui: `HeadlessHost` brings a `StationHost` up from the config (no wizard; a missing file is the defaults plus the command line) and `HeadlessSession` drives the same `ChatSession` and `PerfRun` the activities do, printing `MonitorLine` rows and the report text, and returning 0 for success, 1 for loss or failure, 2 for a bad command line or config. It exists so a script, or an agent driving a two-radio lab over ssh, exercises exactly what an operator would and gets an exit code to test. It takes every clock through a `TimeProvider` like the library, so its tests run on `VirtualClock`.

## 6c. Packaging and updates

The release attaches one `.deb` per architecture under a name with **no version in it**:
`pdn-qso_amd64.deb`, `pdn-qso_arm64.deb`, `pdn-qso_armhf.deb`. The version is in the package's
own control data, where dpkg reads it, and in the release title.

Updates go through apt. `release.yml` ends by sending a `release-published` dispatch to
`packet-net/apt`, which mirrors every `.deb` on each listed repo's `releases/latest` into its
pool, signs the index and publishes it; pdn-qso is in that repo's `sources.txt`. A release
marked prerelease (any version with a hyphen, `0.3.0-rc1`) is invisible to `releases/latest`,
so an rc never reaches apt. The dispatch is a hard requirement: if it cannot be sent, the
release job fails rather than leaving apt stale until the daily rebuild.

There used to be a `pdn-qso --upgrade` that fetched and installed the current release itself.
It was removed once the apt repository existed: two update paths for one package is one too
many, and apt is the one every other packet-net tool uses.

## 6d. Time in the tests

**No test reads the wall clock.** Two of them decided things by it and both failed on a loaded
CI runner in one day; the fix is structural rather than a larger number.

- **`VirtualClock`** is a `TimeProvider` with its own timer queue. It starts at a fixed instant
  and moves only when something moves it. Every `Station`, `ChatSession`, `FileSender`,
  `FileReceiver` and `PerfRun` in a test is given one.
- **`VirtualTime`** drives it. `WaitForAsync(fact)` waits for something to become true with **no
  deadline at all**: a deadline is a wall-clock measurement, and a test that hangs is a finding
  the runner reports honestly. `RunAsync`/`UntilAsync` let the clock move so protocol timeouts
  fire, on one rule: let everything runnable run, and move the clock on only when nothing is
  busy and nothing has moved since the last look.
- **The one real-time class bounds its waits in the medium's own units.** `PipeDeviceTests`
  runs on real FIFOs paced to the wall clock, and there the no-deadline rule inverts: under
  CPU starvation a held-off writer leaves the paced reader padding the middle of the burst
  with silence, the frame is genuinely lost, and a wait with no bound turns that loss into a
  suite that never finishes (issue #23: three hangs in fifty-six runs at six-fold
  oversubscription). `VirtualTime.WaitForWithinAirAsync` waits for the fact until the
  receiving device has pumped a generous multiple of the audio the awaited frame occupies,
  counted off the device's own pump, then fails saying how much air passed and how much real
  audio the pipe delivered. Still not a deadline: a starved box pumps its air late and the
  budget stretches with it, so the verdict is a statement about the link and not the machine.
  The budget cannot be counted in real samples alone - real audio stops accruing when the
  sender falls silent, so a lost frame would freeze that counter below any budget and the
  wait would hang exactly as before.
- **Anything the clock must not be run past has to say so from the instant it takes the work
  on**, not from when its own pump wakes up: `AudioLink.Carrying` (a burst in the air),
  `ChatSession.Sending` (an answer owed, counted where the frame is posted),
  `FileReceiver.Busy`, `FileSender.Busy` (work in hand for all of a transfer but the listening
  gap), `PerfRun.Answered`. A flag raised late leaves a gap, and the gap is where a timeout
  fires against an answer that was already on its way.
- **The flag is only half of it: the loop that moves the clock has to be given every party
  that has one.** Issue #18 was a test that handed the settle loop its receiver and not its
  sender, so the clock was free to move across everything the sender did between transmissions.
  It ran eighty seconds ahead of a station that was mid-turn, and the sender's own patience
  came due against a receiver that was still answering; the receiver then stopped, because from
  where it stood the sender really had been silent for a whole patience. Under eight CPU
  burners that was sixteen runs in sixty. The tell is a transfer whose elapsed time is two or
  three times what the intervals allow for, and the fix is the argument, not a larger patience.
- **A party that parks on a timer has to raise its flag in the timer's own callback**, not in
  the continuation that follows the await. Handing the sender to the loop left one run in
  sixty, with the same tell: a listening gap of ten seconds that the trace showed lasting
  forty-eight, with the sender's flag down for all of it. The callback runs where the clock is
  moved, before the loop looks again; the continuation runs whenever the machine next gives
  the task a thread, and the settle loop meanwhile walks the other end's poll timer half a
  second at a time for as long as it sits there. None of this shows on a quiet box, because
  the continuation is then run inline inside the clock's own advance and the flag is back up
  before the loop can look; under load it is queued instead, and that is the whole difference.
  `FileSender.ListenAsync` now keeps a timer of its own and puts the flag back up inside it,
  and the gap also ends where a Done is decoded rather than where the transfer's loop is next
  scheduled. `FileReceiver.PauseAsync` had the same shape and was caught at it the same way
  (issue #20): instrumented under sixteen CPU burners, the clock ran seconds of the protocol's
  time past a receiver whose poll tick had fired, six times in ten full-suite runs. It polls
  on a timer of its own now, with the flag down only while the wait is genuinely open; the
  flag covers the whole of the run otherwise, which is the sender's exact shape. Two details
  are load-bearing. The safe direction for the timer's write is towards busy: a flag the
  callback raises and the next turn clears hangs the suite the moment any tick lands with no
  turn behind it to clear it - one poll timer left undisposed past its own park did exactly
  that, deterministically. And a callback can still be in flight while its timer is being
  disposed, so the write is pinned to its own park by a generation, or a stale one would
  mark a later park not-parked and freeze the loop against a receiver that is genuinely
  waiting.
- **A wake must not travel through a ledger that can lose it.** The receiver's park used to be
  woken by a semaphore the frame handler released. A `SemaphoreSlim` grants a released permit
  to the head async waiter through a queued completion, and a waiter being cancelled - which
  the poll winning the race does to the losing wait, every park - wins that race sometimes,
  and the permit evaporates. The frame is then in the inbox with nobody coming back for it:
  on the air that is one wasted poll interval, but under a settle loop it is the hang, because
  the frame holds Busy true, so the clock is never moved, so the tick that would have rescued
  it never fires. This was caught in a dump of a loaded run (issue #20): one frame queued, no
  permit, both waits pending, the settle loop spinning, the sender parked in its listening
  gap. The park now publishes a fresh `TaskCompletionSource` with a full fence before it looks
  at the inbox, and the handler completes it with the matching fence after it enqueues, so a
  frame is either seen by the look or wakes the signal, and there is no interleaving in which
  it does neither.
- **A test that moves the clock itself is bound by the same rule as the loop that does**, and
  by one more: it may not assume its own handler got there first. A handler subscribed after a
  session's runs second on the same frame, which puts it after the acknowledgement has been
  stamped and not ahead of everything else, because that stamp is what released the task
  waiting for the answer; the line can be delivered, returned and asserted on while the handler
  is still queued. Wait for the fact that the jump happened. And the jump must not land inside
  the sending end's own measurement of the burst it has just put out: that station released the
  channel before the far end answered, and its pump stamps the burst's air time and its finish
  afterwards, so time moved across that window is charged to the burst and comes back as a
  round trip the size of the jump. `ChatSession.Sending` goes down only once the pump has
  stamped what it measured, which makes it the fact to wait for. Both of these had
  `An_Acknowledgement_Already_In_Hand_Beats_Its_Own_Patience` red on loaded full-suite runs, in
  three shapes: a clock that had not moved at all, one that had moved by the patience rather
  than by the jump (the settle loop's own step, taken while the handler was still queued), and
  a round trip the size of the jump. Every one of them is the test's and not the library's:
  driven with the gap injected rather than waited for, the session's own figures read
  `air=6s trip=0`, so the round trip was stamped where the answer arrived, exactly as it says
  it is, and the six seconds came in through the air time.
- **A rig may charge for air time** by subscribing `AudioLink.Carried` to its clock, which moves
  it by each burst's own sample count over the link's rate. The file transfer tests do, because
  a sender that transmits for free can pour symbols for ever without a patience measured in
  seconds ever coming due. Their intervals are the shipped defaults' shape, an order of
  magnitude quicker, because a block takes about a second at 1200 baud and an interval shorter
  than that is not a test of anything.

**The rig itself must not let the machine vote either.** Two things were found doing this and
both are properties of the rig rather than of any test:

- `AudioLink` drew its noise from one `Random` shared by both ends and consumed in whatever
  order the two stations happened to transmit. The lossy transfer test therefore saw a
  different link every run. Each burst now draws noise seeded by which end sent it and how many
  that end has sent, so the tenth frame from a station always meets the same noise however the
  two ends interleave. Counted per direction, so one end's traffic cannot shift the other's.
- A receiving run is started by a call and is not listening until it has subscribed. On the air
  the far end is never started by the same keystroke; in a test it is, and the first frame of
  the run goes to nobody. `PerfRun.Listening` says when it would really hear something.
- **A medium that models a collision has to decide it in the protocol's time, not in the
  machine's.** `HalfDuplexChannel` built to collide keeps the queue - two threads inside one
  channel object is a data race, not a collision - and adds what matters: a station is keyed
  from the moment it enters a send until its burst ends, a burst begun with the far end already
  keyed is talked over, and neither station hears the other's frame. Both decisions to key up
  happen at one instant of the clock and on different threads, so before a burst begins the
  medium waits for the far end to either key up or have nothing in hand, using the same `Busy`
  flags the settle loop is given. That costs nothing on the clock, because the clock cannot move
  while either party has work in hand, and it turns "whichever thread won" into a fact about the
  protocol. The same flags are what `IStation.Busy` answers there: the far end's transmitter is
  up while it is between two back-to-back bursts, because this rig computes a burst in
  milliseconds however many seconds of air it is charged, and reading those microsecond gaps
  literally would flatter a receiver waiting for the channel to go quiet by three orders of
  magnitude. Two bursts that overlap on air cost about as much of it as the longer; queued one
  behind the other here they cost the sum, so a collision is a frame time dearer in this rig
  than on air, which errs the safe way.

**What was tried and does not work.** An exact quiescence signal - each party publishing the
clock time it has caught up with, and counting as busy until it has - deadlocks. An air-time
advance from the transmitting thread can move the clock between a party observing the time and
parking on its next timer, and that party then waits for a clock that is waiting for it. The
margin above (sixteen quiet rounds) is a margin and is described as one.

Driving this found five defects in the library that the wall clock had been covering: a ping
timeout armed before the frame it timed had been sent, two timeouts whose timers were left
running after the answer arrived, a receiver that sat on a queued frame until its next poll tick
instead of answering when it arrived, no way for a caller to know a receiving run had started,
and (filed as #11, and fixed since) a finished receiver whose Done frames are all lost going
quiet while the sender spends its whole patience on it.

### 6e. An answer in hand beats its own stopwatch

Issue #12 recorded a frame that occasionally went missing on a noiseless link and put it down to
the modem. It was not the modem. Driven directly, with nothing of this repo in the path, the
modems decoded five thousand frames out of five thousand under a dozen CPU burners; the fault was
here, and it was not a lost frame at all. It was a lost **answer**.

The shape of it, and the rule that comes out of it:

- **A timeout is only a timeout when the answer is not already in hand.** `Task.WaitAsync(timeout)`
  is a race between the answer and the timer, and a `TaskCompletionSource` that runs its
  continuations asynchronously - which every one of ours does, because answering from inside the
  far station's transmit would re-enter it - hands the answer's continuation to the thread pool
  and lets the timer fire while it is still queued. On the wall clock that window is nanoseconds
  wide. On a clock a test drives it is however long the machine takes to give the task a thread,
  and the timer fires the instant the settle loop decides to move time on. `ChatSession` was
  retransmitting lines the far end had acknowledged, and `PerfRun`'s frame wait was reporting an
  answer it had decoded as no answer at all. Both now ask what arrived rather than who won.
- **Measure where it happened, not where it was noticed.** A round trip read when the waiting
  task next gets a thread includes the machine's queue, which on a busy box is the larger of the
  two numbers. The acknowledgement's arrival is stamped in the receive handler and the
  transmission's end in the transmit pump, and the figure is the difference between those.
- **The party waiting for an answer needs a flag too, not just the party that owes one.** The
  rule above has always been written from the responder's side: an answer is owed from the
  instant the frame is taken in. The asking side has the same gap and had nothing to say about
  it. What a probe is waiting for arrives on the far station's transmitting thread, and the
  asking run resumes whenever the machine next gives it a thread; move the clock through that
  and the probe's own patience fires against a reply the station has already decoded.
  `PerfRun.Answered` is the flag, in the shape of `AudioLink.Carrying`: raised where the frame
  is decoded, put down where the run takes it up.
- **A flag that says "work in hand" has to stay up for the whole of the work.** `FileReceiver`
  raised it while frames sat in its inbox and while it was transmitting, and put it down in
  between - which is where the last symbol is peeled, the CRC checked and the file written. The
  clock could be moved through that gap, and the sender then poured symbols at a receiver that
  was about to say Done. It now covers the turn, and is put down only for the waits: the poll
  and the Done linger, which are over when the clock says so and would otherwise be waiting for
  a clock that was waiting for them.

The general form of the last one is already the rule at the top of this section. The first two
are the same rule from the other side: **a decision must not depend on which continuation the
machine ran first either.** Both are real on the air as well - a needless retransmission costs air
time, and a round-trip figure that is really a thread-pool measurement is not a measurement - so
the fix belongs in the library rather than in a bigger margin in the rig.

### 6f. A noiseless link is not a perfect link, and a test may not draw its own audio at random

Issue #17 was the last surviving shape of #12: `A_Stream_Run_Fills_In_A_Table_At_Both_Ends` came
back with `heard 7` of eight, twice in twenty-five full-suite runs under eight CPU burners, and
never with the class on its own. It is not load, it is not a race, and it is not the counting;
the whole thing is a lottery over what the test puts on the air. The rate is one run in
sixty-four, busy machine or idle, and two in twenty-five is what a small sample of that looks
like.

- **The session byte rides in every frame, and it is random when it is not given.** A stream run
  with no `Session` therefore modulates different audio every time it runs, so the test is one
  draw from 256 rather than a measurement of anything. The perf library's own tests pin theirs
  and say why; the two end-to-end tests in `PerfActivityModelTests` went through
  `PerfActivityModel`, which has no session to set, and did not.
- **Four of those 256 draws do not decode.** Swept exhaustively through the whole rig, sessions
  194, 219, 233 and 240 each lose exactly one frame - seq 7, 5, 1 and 3 respectively - every
  time, and the other 252 lose none. Same value, same frame, run after run: the failure was
  deterministic all along and the load was a coincidence of when the die came up.
- **The frame never reaches the receiver's decoder at all.** Instrumented at
  `IModem.FrameDecoded`, at `IStation.FrameReceived` and at the run's own counter, all three
  agree: seven arrived. Taken out of the rig entirely - one frame, one fresh modem pair, one
  `RunBurst` - the same frame still does not decode, with `RsFailures` and `CrcFailures` both
  zero, so no branch of the bank ever found sync on it. It is not a corrupted read, it is
  silence.
- **A whisper of noise fixes it.** The same frame decodes first time at 120 dB SNR, and at every
  step down the ladder to 40 dB. What defeats the modem is the mathematically perfect input:
  `AudioChannel.Clean` adds nothing at all. That half of it is pdn-soundmodem's to answer, and
  the four session bytes above are its repro; on the air there is always a noise floor, so
  nothing here is reachable from a radio. It is the bpsk banks and not the modems generally:
  three hundred arbitrary frames through `afsk1200-il2p` on the same channel lost none.

Two rules come out of it, and both are section 6d's rule in different clothes:

- **Nothing a test asserts may depend on a draw, any more than on how busy the machine is.** A
  test that puts random content on the air and then pins an exact frame count is asserting the
  modem's behaviour over a sample space it never looks at. Pin the session.
- **`AudioChannel.Clean` is a perfect wire and not a good channel.** It is the right default for
  a protocol question, and it is not evidence about a modem. An exact frame count over it is a
  claim about one specific piece of audio, so the audio has to be fixed for the claim to mean
  anything twice.

The ordering argument that #17 doubted - a frame crossing on the transmitting thread is counted
before the wrap-up request that follows it - was right, and it is now pinned by
`The_Summary_Is_Exactly_What_The_Receiving_Station_Heard`, which reads the count at the station
and compares it with what came back over the air.

## 7. Phases and agents

A (skeleton + Monitor + devices + settings) first; then B (chat ARQ), C (fountain + file), D (perf) in parallel; E (packaging, README, hand-off). Each phase is a PR with its own tests; the skeleton phase also brings `ci.yml` and `release.yml` (copied in shape from pdn-soundmodem, self-hosted runner labels, release notes from PR titles via `scripts/release-notes.py`).

**What shipped.** All of it, on 2026-08-21, in that order, with a wiring pass between D and E that replaced the placeholder activities with the real ones. Three things the hand-run of two copies over a `pipe:` pair found, which no hermetic test had:

- **Focus.** Switching activity left the input unfocused, so an operator pressed F1, typed their first line and nothing happened at all. The `Shown` seam above, and `CanFocus` on the containers.
- **The rate bridge.** `DecimatingAudioInput` dropped the part-frame tail of every read instead of carrying it into the next one, so a device paced to wall clock (which returns a multiple of the decimation factor only by accident) slipped one to three samples per read and nothing decoded. That is the path every sound card at 48 kHz uses, and the 1:1 pipe test never went near it. Fixed, with a test that pins the ragged-read case against the tidy one.
- **The CSV.** A pipe device is spelled `pipe:<in>,<out>,<rate>` and put two unquoted commas in the device column, making every row three fields wider than its header. RFC 4180 quoting on the text fields.

**The one thing the hand-off left open has since been measured and closed.** A receiver's Done collided with the sender's own transmission and was not heard, so a clean transfer cost a status interval more than it should (issue #8). The hermetic tests could not see it, and neither could scaling the intervals down, because the rig's medium queued a station that wanted the channel instead of letting it collide: on it, a receiver answering into the sender's transmission looks exactly like one answering into silence. `HalfDuplexChannel` can now be built to collide - a station keyed up over another loses both frames, and `IStation.Busy` at each end is the other one's transmitter - and on that rig the fault priced out at four times the air time and two and a half times the symbols, and at twenty-one transfers in a hundred and twenty where the file reached disc and the sender never learned.

The issue offered three cures and asked for a measurement rather than a guess, because the answer changes the air time of every transfer. `DoneCollisionLadderTests` is that measurement, at four signal-to-noise ratios over both media, and it carries the table. The receiver now holds an answer until the channel has been quiet for `quietBeforeAnswering`, a quarter of a second by default, which on a half-duplex link means holding it until the sender's listening gap. It is free where nothing was colliding, and the reason it is free is worth keeping: the sender could not have heard the answer any sooner in any case, because it was transmitting.
