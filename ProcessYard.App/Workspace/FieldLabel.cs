using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal sealed class FieldLabel : WrapPanel
{
    internal const string HelpIconClass = "field-help";
    private const string HelpGlyph = "ⓘ";
    private readonly TextBlock _required = new()
    {
        Text = "* ", Classes = { "failed" }, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly string _label;

    internal FieldLabel(Control field, string label, string hint, bool? required = null, bool requiredWhenEnabled = false)
    {
        this._label = label;
        AutomationProperties.SetName(field, label);
        AutomationProperties.SetHelpText(field, hint);
        this.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Children = { this._required, this._title }
        });
        this.Children.Add(CreateHelp(label, hint));
        SetTitleHint(this, hint);
        this.SetRequired(required);
        if (requiredWhenEnabled)
        {
            this.SetRequired(field.IsEnabled);
            field.PropertyChanged += (_, change) =>
            {
                if (change.Property == IsEnabledProperty)
                {
                    this.SetRequired(field.IsEnabled);
                }
            };
        }
    }

    internal static WrapPanel WithHelp(CheckBox field, string hint)
    {
        var label = (string)field.Content!;
        AutomationProperties.SetName(field, label);
        AutomationProperties.SetHelpText(field, hint);
        var title = new WrapPanel { Children = { field, CreateHelp(label, hint) } };
        SetTitleHint(title, hint);
        return title;
    }

    private void SetRequired(bool? required)
    {
        this._required.IsVisible = required == true;
        this._title.Text = required == false ? $"{this._label} (optional)" : this._label;
    }

    private static Button CreateHelp(string label, string hint)
    {
        var button = new Button
        {
            Content = HelpGlyph,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { HelpIconClass }
        };
        AutomationProperties.SetName(button, $"Help for {label}");
        DesktopApp.SetCommandHint(button, hint);
        return button;
    }

    private static void SetTitleHint(WrapPanel title, string hint)
    {
        title.HorizontalAlignment = HorizontalAlignment.Left;
        title.Background = Brushes.Transparent;
        ToolTip.SetPlacement(title, PlacementMode.Bottom);
        ToolTip.SetTip(title, hint);
    }
}
