using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LaserStudio.App.Dialogs;

/// <summary>First-run laser safety notice (must be acknowledged once).</summary>
public sealed class SafetyNoticeDialog : Window
{
    public SafetyNoticeDialog()
    {
        DialogKit.Setup(this, "Laser safety", 620);
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(DialogKit.Text("⚠ Class 4 laser product", 20, FontWeights.Bold, Brushes.OrangeRed));
        sp.Children.Add(DialogKit.Text(
            "The Hanboost T1 / T1 Pro uses a 445 nm blue diode laser (0.5 W or 1.6 W optical). Direct or reflected light can cause " +
            "permanent eye damage in a fraction of a second and can ignite materials.", 13));
        foreach (var line in new[]
        {
            "• Wear laser safety glasses rated for 445 nm (OD4+, EN 207) – the enclosure claims are not verified.",
            "• Never leave the machine unattended while it runs. It has NO flame sensor.",
            "• Keep a fire extinguisher / fire blanket within reach and use a non-flammable base.",
            "• Ventilate – smoke from engraving is harmful. Never laser PVC, vinyl, faux leather, PTFE, foams or treated wood.",
            "• Keep children, pets and bystanders away.",
            "• The software E-STOP is not a hardware stop. To cut power instantly, unplug the LOWER (power) USB-C cable.",
            "• The machine has a tilt sensor (~15°); place it on a stable, level surface.",
        })
            sp.Children.Add(DialogKit.Text(line, 13, null, null, 3));
        sp.Children.Add(DialogKit.Muted("Laser Studio defaults to DRY RUN (laser off). Real engraving always requires the red START confirmation."));
        var ack = new CheckBox { Content = "I have read and understood these safety instructions.", Margin = new Thickness(0, 12, 0, 0) };
        sp.Children.Add(ack);
        var ok = DialogKit.Button("Continue", (_, _) => DialogResult = true, "AccentButton");
        ok.IsEnabled = false;
        ack.Checked += (_, _) => ok.IsEnabled = true;
        ack.Unchecked += (_, _) => ok.IsEnabled = false;
        sp.Children.Add(DialogKit.Buttons(ok, DialogKit.Button("Exit", (_, _) => DialogResult = false, isCancel: true)));
        Content = sp;
    }
}
