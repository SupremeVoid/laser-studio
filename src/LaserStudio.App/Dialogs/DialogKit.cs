using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LaserStudio.App.Dialogs;

/// <summary>Tiny helpers to build consistent dialogs in code.</summary>
internal static class DialogKit
{
    public static void Setup(Window w, string title, double width)
    {
        w.Title = title;
        w.Width = width;
        w.SizeToContent = SizeToContent.Height;
        w.ResizeMode = ResizeMode.NoResize;
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        w.ShowInTaskbar = false;
        w.Background = (Brush)Application.Current.FindResource("Bg");
        w.Foreground = (Brush)Application.Current.FindResource("Text");
        w.FontFamily = new FontFamily("Segoe UI");
        w.FontSize = 13;
        // Custom dark chrome (title + close button, see "DialogWindow" in App.xaml). Modality, IsDefault/IsCancel
        // and DialogResult are untouched; the close button sends the same SC_CLOSE as the native X.
        if (Application.Current.TryFindResource("DialogWindow") is Style style) w.Style = style;
        w.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => SystemCommands.CloseWindow(w)));
        if (AppInfo.WindowIcon is { } icon) w.Icon = icon;
    }

    public static TextBlock Text(string s, double size = 13, FontWeight? weight = null, Brush? color = null, double bottom = 6) => new()
    {
        Text = s, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap,
        Foreground = color ?? (Brush)Application.Current.FindResource("Text"), Margin = new Thickness(0, 0, 0, bottom),
    };

    public static TextBlock Muted(string s) => Text(s, 12, null, (Brush)Application.Current.FindResource("Muted"));

    public static Button Button(string text, RoutedEventHandler click, string? style = null, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button { Content = text, MinWidth = 100, Padding = new Thickness(14, 7, 14, 7), IsDefault = isDefault, IsCancel = isCancel };
        if (style is not null) b.Style = (Style)Application.Current.FindResource(style);
        b.Click += click;
        return b;
    }

    public static StackPanel Buttons(params Button[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var b in buttons) p.Children.Add(b);
        return p;
    }

    public static Grid Form(params (string Label, UIElement Field)[] rows)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = rows[i].Label, Foreground = (Brush)Application.Current.FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, i);
            Grid.SetRow(rows[i].Field, i);
            Grid.SetColumn(rows[i].Field, 1);
            g.Children.Add(l);
            g.Children.Add(rows[i].Field);
        }
        return g;
    }

    public static Border Card(UIElement child, Brush? bg = null) => new()
    {
        Background = bg ?? (Brush)Application.Current.FindResource("Panel"),
        BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12), Margin = new Thickness(0, 4, 0, 4),
        Child = child,
    };
}
