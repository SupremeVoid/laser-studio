using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace LaserStudio.App;

/// <summary>Custom title bar (WindowChrome): caption buttons, maximized-state layout, icon / system menu, About.</summary>
public partial class MainWindow
{
    private const double TitleBarHeight = 36;

    private void InitWindowChrome()
    {
        if (AppInfo.WindowIcon is { } icon) Icon = icon;
        CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => SystemCommands.MinimizeWindow(this)));
        CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) => ToggleMaximize()));
        CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (_, _) => SystemCommands.RestoreWindow(this)));
        // SC_CLOSE, exactly like the native X: the Closing handler (unsaved changes, running job -> E-STOP) still runs.
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => SystemCommands.CloseWindow(this)));
        StateChanged += (_, _) => UpdateChromeForState();
        SourceInitialized += (_, _) => UpdateChromeForState();
        DpiChanged += (_, _) => UpdateChromeForState();
        Activated += (_, _) => TitleText.Foreground = (Brush)FindResource("Text");
        Deactivated += (_, _) => TitleText.Foreground = (Brush)FindResource("Muted");
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    /// <summary>
    /// A maximized WindowChrome window is as large as the work area plus its (invisible) sizing frame on every side,
    /// so without compensation the outer few pixels – title bar buttons included – would be off-screen. Pad by exactly
    /// that frame while maximized (the taskbar stays uncovered: the OS sizes the window to the work area), and show the
    /// 1px border only in the normal state.
    /// </summary>
    private void UpdateChromeForState()
    {
        bool max = WindowState == WindowState.Maximized;
        double frame = max ? MaximizedFrameDip() : 0;
        RootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
        RootBorder.Padding = new Thickness(frame);
        if (WindowChrome.GetWindowChrome(this) is { } chrome)
        {
            if (chrome.IsFrozen) { chrome = (WindowChrome)chrome.Clone(); WindowChrome.SetWindowChrome(this, chrome); }
            // The caption height is measured from the window's top edge, i.e. including the off-screen frame.
            chrome.CaptionHeight = TitleBarHeight + (max ? frame : 1);
        }
        MaximizeButton.Content = max ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = max ? "Restore down" : "Maximize";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, max ? "Restore" : "Maximize");
    }

    /// <summary>Sizing frame + padded border of a captioned window at this window's DPI, in device-independent units.</summary>
    private double MaximizedFrameDip()
    {
        const int SM_CXSIZEFRAME = 32, SM_CXPADDEDBORDER = 92;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0) scale = 1;
        try
        {
            uint dpi = (uint)Math.Round(96 * scale);
            int px = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            if (px > 0) return px / scale;
        }
        catch (EntryPointNotFoundException) { } // Windows < 10 1607
        int sys = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
        return sys > 0 ? sys / scale : SystemParameters.WindowResizeBorderThickness.Left + 4;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    /// <summary>Click on the title-bar icon opens the window's system menu below it (like the native icon).</summary>
    private void TitleIcon_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        e.Handled = true;
        var dpi = VisualTreeHelper.GetDpi(this);
        var p = TitleIcon.PointToScreen(new Point(0, TitleIcon.ActualHeight)); // device pixels
        SystemCommands.ShowSystemMenu(this, new Point(p.X / dpi.DpiScaleX, p.Y / dpi.DpiScaleY));
    }

    private void About_Click(object sender, RoutedEventArgs e) => new Dialogs.AboutDialog { Owner = this }.ShowDialog();
}
