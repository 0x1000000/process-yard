using Avalonia.Controls;
using Avalonia.Layout;

namespace ProcessYard.App.Workspace;

internal sealed class CatalogRowSummary : StackPanel
{
    private const double StatusSpacing = 2;

    internal CatalogRowSummary(Control label, Control status)
    {
        this.Orientation = Orientation.Vertical;
        this.Spacing = StatusSpacing;
        this.Children.Add(label);
        this.Children.Add(status);
    }
}
