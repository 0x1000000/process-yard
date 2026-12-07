using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using ProcessYard.App.Workspace;

namespace ProcessYard.App.DebugUi;

internal sealed class DebugUiHost(string profile, byte[] credential) : IDisposable
{
    private const string AddressFile = "debug-ui.url";
    private const string EnabledValue = "1";
    private const string ProfileMarkerFile = ".processyard-debug-profile";
    private const string MutexNamePrefix = @"Local\ProcessYard.Debug.";
    private const string BearerPrefix = "Bearer ";
    private const string WindowQueryParameter = "window";
    private const string PromptControlName = "Prompt";
    private const string WindowsPath = "/windows";
    private const string TreePath = "/tree";
    private const string ScreenshotPath = "/screenshot";
    private const string ActionsPath = "/actions";
    private const string PngContentType = "image/png";
    private const string InvokeOperation = "invoke";
    private const string ToggleOperation = "toggle";
    private const string EditOperation = "edit";
    private const string OpenOperation = "open";
    private const string CloseOperation = "close";
    private const string SelectOperation = "select";
    private const string ScrollOperation = "scroll";
    private const string FocusOperation = "focus";
    private const int TokenHexLength = 64;
    private const int MaxRequestBodyBytes = 16 * 1024;
    private const int ShutdownTimeoutSeconds = 3;
    private const int MaxScreenshotDimensionPixels = 8192;
    private const double LogicalDpi = 96;

    private readonly Dictionary<string, Control> _elements = [];
    private WebApplication? _host;
    private Window? _snapshotWindow;

    internal string Profile { get; } = profile;

    internal string MutexName => MutexNamePrefix +
                                 Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(this.Profile.ToUpperInvariant())));

    internal static DebugUiHost? Open(string normalProfile)
    {
        if (Environment.GetEnvironmentVariable(DebugUiEnvironmentVariableNames.Enabled) != EnabledValue)
        {
            return null;
        }

        var requested = Environment.GetEnvironmentVariable(DebugUiEnvironmentVariableNames.Profile);
        var token = Environment.GetEnvironmentVariable(DebugUiEnvironmentVariableNames.Token);
        if (requested is null || !Path.IsPathFullyQualified(requested) || token is not { Length: TokenHexLength } ||
            !token.All(Uri.IsHexDigit))
        {
            throw new InvalidOperationException(
                $"Debug UI requires an absolute isolated profile and a {TokenHexLength}-digit hexadecimal token."
            );
        }

        var directory = new DirectoryInfo(requested);
        var normal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalProfile));
        var path = Path.TrimEndingDirectorySeparator(directory.FullName);
        if (string.Equals(path, normal, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(normal + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            normal.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(path, ProfileMarkerFile)))
        {
            throw new InvalidOperationException($"Debug UI requires a dedicated directory marked with {ProfileMarkerFile}.");
        }

        for (var ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
        {
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Debug profile directories must not use reparse points.");
            }
        }

        if (directory.EnumerateFileSystemInfos().Any(static item => (item.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException("Debug profile files must not use reparse points.");
        }

        return new(path, Encoding.ASCII.GetBytes(BearerPrefix + token));
    }

    internal void Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
            }
        );
        var host = builder.Build();
        this._host = host;
        host.Run(this.HandleAsync);
        host.StartAsync().GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(this.Profile, AddressFile), host.Urls.Single());
    }

    public void Dispose()
    {
        if (this._host is not { } host)
        {
            return;
        }

        File.Delete(Path.Combine(this.Profile, AddressFile));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownTimeoutSeconds));
        // The desktop dispatcher has stopped. Run host cleanup without its synchronization context.
        Task.Run(async () =>
                {
                    await host.StopAsync(deadline.Token);
                    await host.DisposeAsync();
                }
            )
            .GetAwaiter()
            .GetResult();
    }

    private async Task HandleAsync(HttpContext context)
    {
        var header = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
        if (!CryptographicOperations.FixedTimeEquals(credential, header) ||
            !string.Equals(context.Request.Host.Host, IPAddress.Loopback.ToString(), StringComparison.Ordinal) ||
            context.Request.Headers.ContainsKey(HeaderNames.Origin))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var path = context.Request.Path.Value;
        var windowId = context.Request.Query[WindowQueryParameter].ToString();
        if (HttpMethods.IsGet(context.Request.Method))
        {
            switch (path)
            {
                case WindowsPath:
                    var windows = await Dispatcher.UIThread.InvokeAsync(()
                        => Windows()
                            .Select(static window => new DebugWindow(
                                    Id(window),
                                    window.Title,
                                    window.Bounds.Width,
                                    window.Bounds.Height
                                )
                            )
                            .ToArray()
                    );
                    await context.Response.WriteAsJsonAsync(
                        windows,
                        DebugUiJson.Default.DebugWindowArray,
                        cancellationToken: context.RequestAborted
                    );
                    return;
                case TreePath:
                    var tree = await Dispatcher.UIThread.InvokeAsync(() => this.ReadTree(windowId));
                    if (tree is not null)
                    {
                        await context.Response.WriteAsJsonAsync(
                            tree,
                            DebugUiJson.Default.DebugElementArray,
                            cancellationToken: context.RequestAborted
                        );
                        return;
                    }

                    break;
                case ScreenshotPath:
                    var png = await Dispatcher.UIThread.InvokeAsync(() => Screenshot(windowId));
                    if (png is not null)
                    {
                        context.Response.ContentType = PngContentType;
                        await context.Response.Body.WriteAsync(png, context.RequestAborted);
                        return;
                    }

                    break;
            }
        }
        else if (path == ActionsPath && HttpMethods.IsPost(context.Request.Method))
        {
            DebugAction? action;
            try
            {
                action = await JsonSerializer.DeserializeAsync(
                    context.Request.Body,
                    DebugUiJson.Default.DebugAction,
                    context.RequestAborted
                );
            }
            catch (JsonException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            context.Response.StatusCode = action is not null && await Dispatcher.UIThread.InvokeAsync(() => this.Act(action))
                ? StatusCodes.Status204NoContent
                : StatusCodes.Status409Conflict;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private DebugElement[]? ReadTree(string windowId)
    {
        this._elements.Clear();
        this._snapshotWindow = FindWindow(windowId);
        if (this._snapshotWindow is not { } window)
        {
            return null;
        }

        var snapshot = Guid.NewGuid().ToString("N");
        // Workspace prompts share the window with the disabled page underneath them.
        var shell = window.GetVisualDescendants().OfType<DesktopShell>().FirstOrDefault();
        var prompt = shell is { HasPrompt: true } ? shell.FindControl<ContentControl>(PromptControlName) : null;
        var elements = ((Control?)prompt ?? window).GetVisualDescendants()
            .OfType<Control>()
            .Where(static control => control.IsEffectivelyVisible && (AutomationProperties.GetName(control) is not null ||
                                                                      control is Button or MenuItem or ComboBox or TabControl
                                                                          or TextBox or ScrollViewer or Expander or TextBlock)
            );
        return elements.Select((control, index) =>
                {
                    var id = $"{snapshot}:{index}";
                    this._elements.Add(id, control);
                    var position = control.TranslatePoint(default, window);
                    var label = AutomationProperties.GetName(control) ?? control switch
                    {
                        Button { Content: string name } => name,
                        MenuItem { Header: string name } => name,
                        TextBlock text when text is not SelectableTextBlock => text.Text,
                        _ => control.Name
                    };
                    return new DebugElement(
                        id,
                        control.GetType().Name,
                        label,
                        control.IsEffectivelyEnabled,
                        position?.X,
                        position?.Y,
                        control.Bounds.Width,
                        control.Bounds.Height
                    );
                }
            )
            .ToArray();
    }

    private bool Act(DebugAction action)
    {
        var window = this._snapshotWindow;
        if (window is null || !Windows().Contains(window) || action.Id is null ||
            !this._elements.TryGetValue(action.Id, out var control) || GetWindow(control) != window ||
            !control.IsEffectivelyEnabled || !control.IsEffectivelyVisible)
        {
            return false;
        }

        // An action can change layout or replace controls. Require a fresh tree for the next action.
        this._elements.Clear();
        switch (action.Operation, control)
        {
            case (InvokeOperation, Button button):
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return true;
            case (InvokeOperation, MenuItem menu):
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                return true;
            case (ToggleOperation, CheckBox check):
                check.IsChecked = check.IsChecked != true;
                return true;
            case (ToggleOperation, Expander expander):
                expander.IsExpanded = !expander.IsExpanded;
                return true;
            case (EditOperation, TextBox field)
                when !field.IsReadOnly && field.PasswordChar == default && action.Text is not null:
                field.Text = action.Text;
                return true;
            case (OpenOperation, ComboBox choice):
                choice.Focus();
                choice.IsDropDownOpen = true;
                return true;
            case (CloseOperation, ComboBox choice):
                choice.IsDropDownOpen = false;
                return true;
            case (SelectOperation, ComboBox choice) when action.Index is >= 0 && action.Index < choice.ItemCount:
                choice.SelectedIndex = action.Index.Value;
                return true;
            case (SelectOperation, TabControl tabs) when action.Index is >= 0 && action.Index < tabs.ItemCount:
                tabs.SelectedIndex = action.Index.Value;
                return true;
            case (ScrollOperation, ScrollViewer scroll)
                when action.X is { } x && action.Y is { } y && double.IsFinite(x) && double.IsFinite(y):
                scroll.Offset = new Vector(x, y);
                return true;
            case (FocusOperation, _):
                return control.Focus();
            default:
                return false;
        }
    }

    private static Window? GetWindow(Control control) => TopLevel.GetTopLevel(control) as Window;

    private static Window[] Windows()
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.Where(static window => window.IsVisible).ToArray()
            : [];

    private static string Id(Window window) => (window.TryGetPlatformHandle()?.Handle ?? 0).ToString();

    private static Window? FindWindow(string id) => Windows().FirstOrDefault(window => id == Id(window));

    private static byte[]? Screenshot(string id)
    {
        if (FindWindow(id) is not { } window || window.Bounds.Width <= 0 || window.Bounds.Height <= 0)
        {
            return null;
        }

        var scale = window.RenderScaling;
        var size = PixelSize.FromSize(window.Bounds.Size, scale);
        if (size.Width > MaxScreenshotDimensionPixels || size.Height > MaxScreenshotDimensionPixels)
        {
            return null;
        }

        using var bitmap = new RenderTargetBitmap(size, new Vector(LogicalDpi * scale, LogicalDpi * scale));
        bitmap.Render(window);
        using var bytes = new MemoryStream();
        bitmap.Save(bytes, new PngBitmapEncoderOptions());
        return bytes.ToArray();
    }
}