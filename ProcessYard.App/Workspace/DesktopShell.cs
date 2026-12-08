using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopShell : UserControl
{
    internal DesktopShell(Control footer)
    {
        this.InitializeComponent();
        this.Footer.Content = footer;
        DesktopApp.SetCommandHint(this.AppsButton, "Browse apps and groups, run them, or inspect output.");
        DesktopApp.SetCommandHint(this.SettingsButton, "Manage catalog storage, local automation, and desktop preferences.");
        DesktopApp.SetCommandHint(this.AboutButton, "View the ProcessYard version, project repository, and license.");
    }

    internal Control? Page
    {
        get => this.Workspace.Content as Control;
        set => this.Workspace.Content = value;
    }

    internal bool HasPrompt => this.Prompt.IsVisible;

    internal void ShowNotice(string? message)
    {
        this.NoticeText.Text = message;
        this.Notice.IsVisible = message is not null;
    }

    internal async Task<bool> ShowPromptAsync(
        string title,
        Control body,
        string action,
        Func<bool>? accept = null,
        bool showCancel = true,
        string? actionHint = null)
    {
        if (this.HasPrompt)
        {
            return false;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new Button { Content = action, Classes = { "command" } };
        DesktopApp.SetCommandHint(confirm, actionHint ?? $"{action} for {title.ToLowerInvariant()}.");
        confirm.Click += (_, _) =>
        {
            if (accept?.Invoke() != false)
            {
                completion.TrySetResult(true);
            }
        };
        var commands = new ActionStrip { Children = { confirm } };
        Button? cancel = null;
        if (showCancel)
        {
            cancel = new Button { Content = "Cancel", Classes = { "command" } };
            DesktopApp.SetCommandHint(
                cancel,
                "Close this prompt and return to the current page without applying the action (Esc)."
            );
            cancel.Click += (_, _) => completion.TrySetResult(false);
            commands.Children.Add(cancel);
        }

        var content = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12 };
        content.Children.Add(new TextBlock { Text = title, Classes = { "section-title" } });
        Grid.SetRow(body, 1);
        content.Children.Add(body);
        Grid.SetRow(commands, 2);
        content.Children.Add(commands);
        var card = new Border
        {
            Classes = { "card" },
            MaxWidth = 600,
            Margin = new Thickness(24),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        var overlay = new Border { Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), Child = card };
        overlay.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                completion.TrySetResult(false);
            }
        };
        var previousFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var firstButton = cancel ?? confirm;
        firstButton.Loaded += (_, _) => firstButton.Focus();
        this.ShellContent.IsEnabled = false;
        this.Prompt.Content = overlay;
        this.Prompt.IsVisible = true;
        try
        {
            return await completion.Task;
        }
        finally
        {
            this.Prompt.IsVisible = false;
            this.Prompt.Content = null;
            this.ShellContent.IsEnabled = true;
            previousFocus?.Focus();
        }
    }

    internal void UpdateNavigationSelection(bool settings)
    {
        var about = this.Page is AboutPage;
        this.AppsButton.Classes.Set("selected", !settings && !about);
        this.SettingsButton.Classes.Set("selected", settings);
        this.AboutButton.Classes.Set("selected", about);
    }
}
