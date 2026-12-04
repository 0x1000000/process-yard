using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal static class InterfaceIcon
{
    internal const string StopAction = "StopAction";

    internal static ContentControl Create(string key)
    {
        var icon = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        SetIcon(icon, key);
        return icon;
    }

    internal static IDisposable SetIcon(ContentControl icon, string key)
        => icon.Bind(StyledElement.ThemeProperty, new DynamicResourceExtension(key + "Icon"));

    internal static Control Label(string key, string label, bool onAccent = false, double? iconSize = null)
        => Label(
            key,
            new TextBlock
            {
                Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            },
            onAccent,
            iconSize
        );

    internal static Control Label(string key, Control label, bool onAccent = false, double? iconSize = null)
    {
        var icon = Create(key);
        if (onAccent)
        {
            icon.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension("YardOnAccent"));
        }

        Control glyph = iconSize is { } size
            ? new Viewbox { Width = size, Height = size, Child = icon, VerticalAlignment = VerticalAlignment.Center }
            : icon;
        glyph.Margin = new Thickness(0, 0, 7, 0);
        DockPanel.SetDock(glyph, Dock.Left);
        return new DockPanel { Children = { glyph, label } };
    }

    internal static void SetButtonLabel(Button button, string icon, string label, bool onAccent = false)
    {
        button.Content = Label(icon, label, onAccent);
        AutomationProperties.SetName(button, label);
    }
}