using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LaserStudio.App;

/// <summary>
/// Startup splash: icon, name, version, build commit and author. Shown by <see cref="App"/> while the main window is
/// constructed; closed by the main window once it is loaded.
/// </summary>
internal sealed class SplashWindow : Window
{
    public SplashWindow()
    {
        Title = "Laser Studio";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = true;
        Topmost = true;
        Background = (Brush)Application.Current.FindResource("Bg");
        if (AppInfo.WindowIcon is { } ico) Icon = ico;

        var muted = (Brush)Application.Current.FindResource("Muted");
        var text = (Brush)Application.Current.FindResource("Text");
        var accent = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));

        var sp = new StackPanel { Width = 380, Margin = new Thickness(28, 30, 28, 22) };
        sp.Children.Add(new Image
        {
            Source = (ImageSource)Application.Current.FindResource("AppIconImage"),
            Width = 96, Height = 96, Margin = new Thickness(0, 0, 0, 14),
        });
        sp.Children.Add(new TextBlock
        {
            Text = "Laser Studio", FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = text,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        sp.Children.Add(new TextBlock
        {
            Text = "for the Hanboost T1 Pro", FontSize = 12.5, Foreground = muted,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 14),
        });
        string build = AppInfo.Commit is { Length: > 0 } c ? c[..Math.Min(7, c.Length)] : "local build";
        sp.Children.Add(new TextBlock
        {
            Text = $"Version {AppInfo.Version}  ·  Build {build}", FontSize = 13, Foreground = text,
            FontFamily = new FontFamily("Segoe UI"), HorizontalAlignment = HorizontalAlignment.Center,
        });
        sp.Children.Add(new TextBlock
        {
            Text = "By SupremeVoid", FontSize = 13, Foreground = accent, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 12),
        });
        sp.Children.Add(new TextBlock
        {
            Text = "Starting…", FontSize = 11.5, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center,
        });

        Content = new Border
        {
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"), BorderThickness = new Thickness(1),
            Child = sp,
        };
    }
}
