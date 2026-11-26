using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ProcessYard.App.Workspace;

internal sealed class PointerHints
{
    private const int HoverDelayMilliseconds = 500;

    private readonly Window _window;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(HoverDelayMilliseconds) };
    private Control? _candidate;

    internal PointerHints(Window window)
    {
        this._window = window;
        this._timer.Tick += (_, _) =>
        {
            this._timer.Stop();
            if (this._candidate is { IsEffectivelyVisible: true } control && control.IsAttachedToVisualTree() &&
                ToolTip.GetTip(control) is not null)
            {
                ToolTip.SetIsOpen(control, true);
            }
        };
        window.AddHandler(InputElement.PointerMovedEvent, this.OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(Button.ClickEvent, this.OnClick, RoutingStrategies.Bubble, handledEventsToo: true);
        window.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) => this.Close(),
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        window.AddHandler(
            InputElement.PointerWheelChangedEvent,
            (_, _) => this.Close(),
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        window.PointerExited += (_, args) =>
        {
            if (args.Pointer.Type != PointerType.Touch)
            {
                this.Close();
            }
        };
        window.Deactivated += (_, _) => this.Close();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs args)
    {
        var pointer = args.GetCurrentPoint(this._window);
        var buttons = pointer.Properties;
        if (args.Pointer.Type != PointerType.Mouse || buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed ||
            buttons.IsMiddleButtonPressed || buttons.IsXButton1Pressed || buttons.IsXButton2Pressed)
        {
            return;
        }

        var candidate = this._window.InputHitTest(pointer.Position, enabledElementsOnly: false) is Control hit
            ? FindHint(hit)
            : null;
        if (ReferenceEquals(this._candidate, candidate))
        {
            return;
        }

        this.Close();
        this._candidate = candidate;
        if (candidate is not null)
        {
            this._timer.Start();
        }
    }

    private void OnClick(object? sender, RoutedEventArgs args)
    {
        if (args.Source is Button button && button.Classes.Contains(FieldLabel.HelpIconClass))
        {
            this.Close();
            this._candidate = button;
            ToolTip.SetIsOpen(button, true);
        }
    }

    private void Close()
    {
        this._timer.Stop();
        if (this._candidate is { } control && ToolTip.GetIsOpen(control))
        {
            ToolTip.SetIsOpen(control, false);
        }

        this._candidate = null;

        if (this._window.FocusManager?.GetFocusedElement() is Control focused && ToolTip.GetIsOpen(focused))
        {
            ToolTip.SetIsOpen(focused, false);
        }
    }

    private static Control? FindHint(Control hit)
        => hit.GetSelfAndVisualAncestors()
            .OfType<Control>()
            .FirstOrDefault(static control => ToolTip.GetTip(control) is not null &&
                                              (control.IsEffectivelyEnabled || ToolTip.GetShowOnDisabled(control))
            );
}