using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;

namespace ProcessYard.App.Workspace;

internal static class ClipboardButton
{
    private const double IconSize = 12;

    internal static Button Create(string name, string hint, Func<string?> getText)
    {
        var button = new Button
        {
            Content = new Viewbox { Width = IconSize, Height = IconSize, Child = InterfaceIcon.Create("Copy") },
            Classes = { "command" },
            Padding = new Thickness(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, name);
        DesktopApp.SetCommandHint(button, hint);
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button)?.Clipboard is { } clipboard && getText() is { } text)
            {
                await clipboard.SetTextAsync(text);
            }
        };
        return button;
    }
}
