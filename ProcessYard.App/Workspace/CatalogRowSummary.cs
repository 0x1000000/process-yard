using Avalonia;
using Avalonia.Controls;
using ProcessYard.App.Output;

namespace ProcessYard.App.Workspace;

internal sealed class CatalogRowSummary : Panel
{
    private const double MinimumLabelWidth = 120;
    private const double ColumnGap = 8;
    private const double RowGap = 3;
    private readonly Control _label;
    private readonly GroupCounterIndicators _counts;
    private bool _stacked;

    internal CatalogRowSummary(Control label, GroupCounterIndicators counts)
    {
        this._label = label;
        this._counts = counts;
        this.Children.Add(label);
        this.Children.Add(counts);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        this._counts.Measure(Size.Infinity);
        this._stacked = this._counts.IsVisible &&
                        availableSize.Width < MinimumLabelWidth + ColumnGap + this._counts.DesiredSize.Width;
        if (this._stacked)
        {
            this._counts.Measure(availableSize);
        }

        var countWidth = this._counts.IsVisible && !this._stacked ? ColumnGap + this._counts.DesiredSize.Width : 0;
        this._label.Measure(new Size(Math.Max(0, availableSize.Width - countWidth), availableSize.Height));
        return this._stacked
            ? new Size(
                Math.Max(this._label.DesiredSize.Width, this._counts.DesiredSize.Width),
                this._label.DesiredSize.Height + RowGap + this._counts.DesiredSize.Height
            )
            : new Size(
                this._label.DesiredSize.Width + countWidth,
                Math.Max(this._label.DesiredSize.Height, this._counts.DesiredSize.Height)
            );
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var countWidth = this._counts.IsVisible && !this._stacked ? ColumnGap + this._counts.DesiredSize.Width : 0;
        var labelHeight = this._stacked ? this._label.DesiredSize.Height : finalSize.Height;
        this._label.Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - countWidth), labelHeight));
        if (this._counts.IsVisible)
        {
            var x = this._stacked ? 0 : Math.Max(0, finalSize.Width - this._counts.DesiredSize.Width);
            var y = this._stacked ? labelHeight + RowGap : Math.Max(0, (finalSize.Height - this._counts.DesiredSize.Height) / 2);
            this._counts.Arrange(
                new Rect(x, y, this._stacked ? finalSize.Width : this._counts.DesiredSize.Width, this._counts.DesiredSize.Height)
            );
        }

        return finalSize;
    }
}