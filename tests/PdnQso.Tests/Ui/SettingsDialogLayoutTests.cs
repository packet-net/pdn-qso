using PdnQso.Ui;

namespace PdnQso.Tests.Ui;

/// <summary>
/// The settings form is fixed two-column layout sized for the 80x24 terminal the tool promises.
/// Terminal.Gui cannot be instantiated in the VSTest host, so the geometry is pinned here.
/// </summary>
public class SettingsDialogLayoutTests
{
    [Fact]
    public void The_Settings_Form_Fits_An_80x24_Terminal()
    {
        SettingsDialog.FitsStandardTerminal(out string? problem).Should().BeTrue(problem);
        SettingsDialog.FooterText.Length.Should().BeLessThanOrEqualTo(74);
        SettingsDialog.SecondColumn.Should().BeGreaterThan(
            SettingsDialog.LabelWidth + SettingsDialog.FieldWidth + 1);
    }

    [Fact]
    public void The_Key_Hints_Fit_The_80_Column_Window_And_Name_Listen()
    {
        string hints = MainWindow.KeyHints();
        hints.Length.Should().BeLessThanOrEqualTo(78);
        hints.ToCharArray().Should().OnlyContain(c => c >= 0x20 && c <= 0x7E);
        hints.Should().Contain("F7 Listen");
    }

    [Fact]
    public void The_Settings_Number_Parser_Rejects_Non_Finite_Values()
    {
        SettingsDialog.TryParseFinite("1500", out double value).Should().BeTrue();
        value.Should().Be(1500);
        foreach (string bad in new[] { "NaN", "Infinity", "-Infinity", "abc" })
        {
            SettingsDialog.TryParseFinite(bad, out value).Should().BeFalse(bad);
            value.Should().Be(0);
        }
    }
}
