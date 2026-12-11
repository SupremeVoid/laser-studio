using System.Windows;
using System.Windows.Controls;
using LaserStudio.Core.Profiles;

namespace LaserStudio.App.Dialogs;

/// <summary>Asks which laser head is installed (there is no hardware detection).</summary>
public sealed class ModuleDialog : Window
{
    public LaserModule? Selected { get; private set; }

    public ModuleDialog(IEnumerable<LaserModule> modules, LaserModule current, string? context = null)
    {
        DialogKit.Setup(this, "Which laser module is installed?", 520);
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(DialogKit.Text("Which laser module is installed right now?", 16, FontWeights.SemiBold));
        sp.Children.Add(DialogKit.Muted("Profiles and power limits depend on the module. The machine cannot report it, so please confirm."));
        sp.Children.Add(DialogKit.Muted("Why ask every time? The T1 Pro firmware has no module detection – both heads look identical to the controller, so only you know which one is fitted."));
        if (!string.IsNullOrWhiteSpace(context)) sp.Children.Add(DialogKit.Text(context, 13, FontWeights.SemiBold, (System.Windows.Media.Brush)Application.Current.FindResource("Warn")));
        foreach (var m in modules)
        {
            var b = new Button
            {
                Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(12), HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Children =
                    {
                        DialogKit.Text((m.Id == current.Id ? "● " : "○ ") + m.Name, 15, FontWeights.Bold, null, 2),
                        DialogKit.Muted(m.Notes),
                    },
                },
            };
            if (m.Id == current.Id) b.Style = (Style)Application.Current.FindResource("AccentButton");
            System.Windows.Automation.AutomationProperties.SetName(b, m.Name);
            var mm = m;
            b.Click += (_, _) => { Selected = mm; DialogResult = true; };
            sp.Children.Add(b);
        }
        Content = sp;
    }
}
