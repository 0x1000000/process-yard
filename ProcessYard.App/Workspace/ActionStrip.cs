using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace ProcessYard.App.Workspace;

internal sealed class ActionStrip : ScrollViewer
{
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 7 };

    internal ActionStrip()
    {
        this.Content = this._actions;
        this.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        this.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        this.AllowAutoHide = false;
        this.BringIntoViewOnFocusChange = true;
    }

    internal Controls Children => this._actions.Children;

    protected override Type StyleKeyOverride => typeof(ScrollViewer);
}