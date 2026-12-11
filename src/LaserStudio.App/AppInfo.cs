using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaserStudio.App;

/// <summary>Version and icon of the application (shared by the title bar, dialogs, About and the settings tab).</summary>
internal static class AppInfo
{
    /// <summary>Full informational version, e.g. "0.2.0" or "0.2.0-ci.42+3f2a1b…" (VersionPrefix in Directory.Build.props).</summary>
    public static string InformationalVersion { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>Version without the "+commit" build metadata, for display.</summary>
    public static string Version { get; } = InformationalVersion.Split('+')[0];

    /// <summary>Commit hash from the build metadata, if the SDK embedded one.</summary>
    public static string? Commit { get; } = InformationalVersion.Contains('+') ? InformationalVersion[(InformationalVersion.IndexOf('+') + 1)..] : null;

    private static ImageSource? _icon;
    private static bool _iconLoaded;

    /// <summary>assets/icon.ico embedded as a WPF resource (multi-size, used for Window.Icon / taskbar / Alt+Tab). Null if it cannot be loaded.</summary>
    public static ImageSource? WindowIcon
    {
        get
        {
            if (_iconLoaded) return _icon;
            _iconLoaded = true;
            try
            {
                var f = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.ico", UriKind.Absolute));
                f.Freeze();
                _icon = f;
            }
            catch { _icon = null; } // cosmetic only – the exe icon (ApplicationIcon) is the fallback
            return _icon;
        }
    }
}
