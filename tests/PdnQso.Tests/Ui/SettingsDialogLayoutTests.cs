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
}
