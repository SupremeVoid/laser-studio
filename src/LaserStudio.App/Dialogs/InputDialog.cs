using System.Windows;
using System.Windows.Controls;

namespace LaserStudio.App.Dialogs;

/// <summary>Small text prompt with one or two fields (e.g. profile name, library name + category).</summary>
public sealed class InputDialog : Window
{
    private readonly TextBox _first;
    private readonly TextBox? _second;

    public string Value => _first.Text.Trim();
    public string SecondValue => _second?.Text.Trim() ?? "";

    public InputDialog(string title, string intro, string label, string initial, string? secondLabel = null, string secondInitial = "", bool allowEmptyFirst = false)
    {
        DialogKit.Setup(this, title, 480);
        _first = new TextBox { Text = initial };
        var rows = new List<(string, UIElement)> { (label, _first) };
        if (secondLabel is not null)
        {
            _second = new TextBox { Text = secondInitial };
            rows.Add((secondLabel, _second));
        }
        var sp = new StackPanel { Margin = new Thickness(20) };
        if (!string.IsNullOrEmpty(intro)) sp.Children.Add(DialogKit.Muted(intro));
        sp.Children.Add(DialogKit.Form(rows.ToArray()));
        sp.Children.Add(DialogKit.Buttons(
            DialogKit.Button("OK", (_, _) =>
            {
                if (Value.Length == 0 && !allowEmptyFirst) { _first.Focus(); return; }
                DialogResult = true;
            }, "AccentButton", isDefault: true),
            DialogKit.Button("Cancel", (_, _) => DialogResult = false, isCancel: true)));
        Content = sp;
        Loaded += (_, _) => { _first.Focus(); _first.SelectAll(); };
    }
}
