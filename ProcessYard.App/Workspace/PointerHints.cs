using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ProcessYard.App.Workspace;

internal sealed class PointerHints
{
    private const int HoverDelayMilliseconds = 1000;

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
        window.AddHandler(InputElement.TappedEvent, this.OnTapped, RoutingStrategies.Bubble, handledEventsToo: true);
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
        this.Close();
        var pointer = args.GetCurrentPoint(this._window);
        var buttons = pointer.Properties;
        if (args.Pointer.Type != PointerType.Mouse || buttons.IsLeftButtonPressed || buttons.IsRightButtonPressed ||
            buttons.IsMiddleButtonPressed || buttons.IsXButton1Pressed || buttons.IsXButton2Pressed)
        {
            return;
        }

        if (this._window.InputHitTest(pointer.Position, enabledElementsOnly: false) is Control hit)
        {
            this._candidate = FindHint(hit);
            if (this._candidate is not null)
            {
                this._timer.Start();
            }
        }
    }

    private void OnTapped(object? sender, TappedEventArgs args)
    {
        if (args.Pointer.Type == PointerType.Touch && args.Source is Control source &&
            source.GetSelfAndVisualAncestors()
                    .OfType<Button>()
                    .FirstOrDefault(static button => button.Classes.Contains(FieldLabel.HelpIconClass)) is
                { Parent: Control title } && ToolTip.GetTip(title) is not null)
        {
            this.Close();
            this._candidate = title;
            ToolTip.SetIsOpen(title, true);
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