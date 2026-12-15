using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using ProcessYard.App.Settings;
using ProcessYard.Windows.Displays;
using ProcessYard.Windows.Startup;

namespace ProcessYard.App.Workspace;

internal sealed class DesktopWindow
{
    private const string IconPath = "Assets/ProcessYard.ico";
    private const double FrameAllowanceDips = 48;
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;

    internal DesktopWindow(IClassicDesktopStyleApplicationLifetime desktop, DesktopPreferences preferences)
    {
        this._desktop = desktop;
        var assetBaseUri = new Uri($"avares://{typeof(DesktopApp).Assembly.GetName().Name}/");
        using var iconStream = AssetLoader.Open(new Uri(IconPath, UriKind.Relative), assetBaseUri);
        var icon = new WindowIcon(iconStream);
        var defaults = new DesktopPreferences();
        var window = new Window
        {
            Title = SignInStartup.IsProcessElevated() ? "ProcessYard (Administrator)" : "ProcessYard",
            Icon = icon,
            MinWidth = DesktopLayoutLimits.MinWindowWidth,
            MinHeight = DesktopLayoutLimits.MinWindowHeight,
            Width = Math.Max(
                preferences.Width,
                defaults.Width + Math.Max(0, preferences.NavigationWidth - defaults.NavigationWidth)
            ),
            Height = Math.Max(preferences.Height, defaults.Height),
            WindowState = WindowState.Normal
        };
        RestorePosition(window, preferences);
        _ = new PointerHints(window);
        this.Window = window;
    }

    internal Window Window { get; }

    internal void Show()
    {
        var window = this.Window;
        this._desktop.MainWindow ??= window;
        window.Show();

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    internal DesktopPreferences Capture(DesktopPreferences preferences)
    {
        var window = this.Window;

        if (window.IsVisible && window.WindowState == WindowState.Normal)
        {
            var screen = window.Screens.ScreenFromWindow(window);
            var monitorId = MonitorIdentity.GetDevicePath(screen?.TryGetPlatformHandle()?.Handle ?? 0);
            var workArea = monitorId is not null ? screen?.WorkingArea : null;
            var position = window.Position;
            preferences = preferences with
            {
                Width = Math.Max(window.Bounds.Width, window.MinWidth),
                Height = Math.Max(window.Bounds.Height, window.MinHeight),
                X = position.X,
                Y = position.Y,
                Maximized = false,
                MonitorId = monitorId,
                MonitorOffsetX = position.X - workArea?.X,
                MonitorOffsetY = position.Y - workArea?.Y
            };
        }
        else if (preferences.Maximized)
        {
            preferences = preferences with { Maximized = false };
        }

        return preferences;
    }

    private static void RestorePosition(Window window, DesktopPreferences preferences)
    {
        PixelPoint? savedPosition = preferences.X is { } x && preferences.Y is { } y ? new PixelPoint(x, y) : null;
        var savedMonitor = preferences.MonitorId is { Length: > 0 } savedMonitorId
            ? window.Screens.All.FirstOrDefault(screen => string.Equals(
                    savedMonitorId,
                    MonitorIdentity.GetDevicePath(screen.TryGetPlatformHandle()?.Handle ?? 0),
                    StringComparison.OrdinalIgnoreCase
                )
            )
            : null;
        var savedScreen = savedPosition is { } position
            ? window.Screens.All.FirstOrDefault(screen => screen.WorkingArea.Contains(position))
            : null;

        if ((savedMonitor ?? savedScreen ?? window.Screens.Primary) is { } screen)
        {
            // Leave room for the native window frame and keep the restored window inside the work area.
            var workArea = screen.WorkingArea;
            window.Width = Math.Min(window.Width, Math.Max(1, workArea.Width / screen.Scaling - FrameAllowanceDips));
            window.Height = Math.Min(window.Height, Math.Max(1, workArea.Height / screen.Scaling - FrameAllowanceDips));
            window.MinWidth = Math.Min(window.MinWidth, window.Width);
            window.MinHeight = Math.Min(window.MinHeight, window.Height);

            var sizeWithFrame = PixelSize.FromSize(
                new Size(window.Width + FrameAllowanceDips, window.Height + FrameAllowanceDips),
                screen.Scaling
            );
            var rightmost = Math.Max(workArea.X, workArea.Right - sizeWithFrame.Width);
            var bottommost = Math.Max(workArea.Y, workArea.Bottom - sizeWithFrame.Height);

            if (savedMonitor is not null && preferences.MonitorOffsetX is { } offsetX &&
                preferences.MonitorOffsetY is { } offsetY)
            {
                window.Position = new PixelPoint(
                    (int)Math.Clamp((long)workArea.X + offsetX, workArea.X, rightmost),
                    (int)Math.Clamp((long)workArea.Y + offsetY, workArea.Y, bottommost)
                );
            }
            else if (Equals(savedScreen, screen) && savedPosition is { } saved)
            {
                window.Position = new PixelPoint(
                    Math.Clamp(saved.X, workArea.X, rightmost),
                    Math.Clamp(saved.Y, workArea.Y, bottommost)
                );
            }
            else
            {
                window.Position = new PixelPoint(
                    workArea.X + (rightmost - workArea.X) / 2,
                    workArea.Y + (bottommost - workArea.Y) / 2
                );
            }
        }
    }
}