using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LaserStudio.Core.Settings;

namespace LaserStudio.App.Dialogs;

/// <summary>Help → About: version (AssemblyInformationalVersion), safety notice link and data folder.</summary>
public sealed class AboutDialog : Window
{
    public AboutDialog()
    {
        DialogKit.Setup(this, "About Laser Studio", 520);
        var sp = new StackPanel { Margin = new Thickness(20) };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        head.Children.Add(new Image
        {
            Source = (ImageSource)Application.Current.FindResource("AppIconImage"), Width = 56, Height = 56, Margin = new Thickness(0, 0, 14, 0),
        });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(DialogKit.Text("Laser Studio", 20, FontWeights.Bold, bottom: 2));
        names.Children.Add(DialogKit.Text($"Version {AppInfo.Version}", 13, FontWeights.SemiBold, bottom: 0));
        if (AppInfo.Commit is { Length: > 0 } c)
            names.Children.Add(DialogKit.Muted($"Build {(c.Length > 12 ? c[..12] : c)}"));
        head.Children.Add(names);
        sp.Children.Add(head);

        sp.Children.Add(DialogKit.Text("Lightweight GRBL laser control for the Hanboost T1 / T1 Pro (Grbl_Esp32 1.1h, 55 × 55 mm)."));
        sp.Children.Add(DialogKit.Muted("Class 4 laser: wear 445 nm safety glasses, never leave a running job unattended – the machine has no flame sensor."));

        var safety = new TextBlock { Margin = new Thickness(0, 8, 0, 10) };
        var link = new Hyperlink(new Run("Read the laser safety notice"))
        {
            Foreground = (Brush)Application.Current.FindResource("Accent"),
        };
        link.Click += (_, _) => new SafetyNoticeDialog { Owner = this }.ShowDialog();
        safety.Inlines.Add(link);
        sp.Children.Add(safety);

        sp.Children.Add(DialogKit.Muted("Data folder (settings, profiles, logs, library, projects):"));
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        var open = DialogKit.Button("Open", (_, _) => OpenDataFolder());
        open.MinWidth = 70;
        DockPanel.SetDock(open, Dock.Right);
        row.Children.Add(open);
        row.Children.Add(new TextBox { Text = AppPaths.DataRoot, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12 });
        sp.Children.Add(row);

        sp.Children.Add(DialogKit.Muted($"\n{AppInfo.InformationalVersion} · .NET {Environment.Version}"));
        sp.Children.Add(DialogKit.Buttons(DialogKit.Button("Close", (_, _) => Close(), "AccentButton", isDefault: true, isCancel: true)));
        Content = sp;
    }

    private void OpenDataFolder()
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataRoot}\"") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Could not open the data folder:\n" + ex.Message, "About", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}
