using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal sealed class OverviewItem : Border
{
    private const double TileWidth = 282;
    private const double TilePadding = 16;
    private const double TileMenuSpace = 42;
    private const double TileCommandSpace = 38;
    private const double RowColumnSpacing = 12;
    private const double RowActionSpacing = 7;
    private const double RowHorizontalPadding = 10;
    private const double RowVerticalPadding = 3;
    private const double GridRowSpacing = 3;
    private const double GridSectionSpacing = 10;
    private const double RowTitleVerticalPadding = 4;
    private const double RowCornerRadius = 4;
    private const double TileMenuInset = 8;
    private const double TileCommandBottomInset = 12;
    private const double MaxNameColumnWidth = 500;
    private const double MinStatusColumnWidth = 260;
    private const double ItemBorderWidth = 1;
    private const double PrefixSpacing = 4;
    private const int NameColumn = 0;
    private const int StatusColumn = 1;
    private const int ActionsColumn = 2;

    private readonly Button _navigation;
    private readonly Control _status;
    private readonly Button _menu;
    private readonly ContextMenu _tileContextMenu;
    private readonly Control? _commands;
    private readonly Button _rowNavigation;
    private readonly DockPanel _heading;

    private readonly Grid _gridName = new()
    {
        MaxWidth = MaxNameColumnWidth, ColumnDefinitions = new("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left
    };

    private readonly Grid _tileHeading = new() { ColumnDefinitions = new("*,Auto") };
    private readonly Control? _gridBrowser;
    private readonly StackPanel _tileContent = new() { Spacing = 10 };
    private readonly StackPanel _rowActions = new() { Orientation = Orientation.Horizontal, Spacing = RowActionSpacing };

    internal OverviewItem(
        Button navigation,
        Control title,
        Control status,
        Control prefix,
        Button menu,
        ContextMenu contextMenu,
        Control? commands,
        IReadOnlyList<Control> gridActions,
        Control? gridBrowser,
        Control? tileBrowser)
    {
        this._navigation = navigation;
        this._status = status;
        this._menu = menu;
        this._tileContextMenu = contextMenu;
        this._commands = commands;
        this._gridBrowser = gridBrowser;
        if (tileBrowser is not null)
        {
            Grid.SetColumn(tileBrowser, 1);
            this._tileHeading.Children.Add(tileBrowser);
        }

        this._rowActions.Children.AddRange(gridActions);
        this._rowActions.Background = Brushes.Transparent;
        this._rowActions.HorizontalAlignment = HorizontalAlignment.Left;
        this._rowNavigation = new Button { Focusable = false, Classes = { "overview-tile-body" } };
        this._rowNavigation.Click += (_, _) => this._navigation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        this._gridName.PointerEntered += (_, _) => this.Classes.Add("name-hover");
        this._gridName.PointerExited += (_, _) => this.Classes.Remove("name-hover");
        prefix.Margin = new Thickness(0, 0, PrefixSpacing, 0);
        DockPanel.SetDock(prefix, Dock.Left);
        this._heading = new DockPanel { Children = { prefix, title } };
        this.Classes.AddRange(["card", "overview-tile"]);
        this._navigation.Classes.Add("overview-tile-body");
        this.Padding = new Thickness(0);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    internal static Grid CreateOverviewGrid() => new()
    {
        ColumnDefinitions =
        {
            new ColumnDefinition(GridLength.Auto),
            new ColumnDefinition(GridLength.Auto) { MinWidth = MinStatusColumnWidth },
            new ColumnDefinition(GridLength.Auto),
            // Let the row surface fill the workspace while the visible columns size to their contents.
            new ColumnDefinition(GridLength.Star)
        },
        ColumnSpacing = RowColumnSpacing,
        RowSpacing = GridRowSpacing
    };

    internal static void AddGridSection(Grid grid, string heading, IReadOnlyList<OverviewItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var titleRow = AddRow(grid);
        var title = new TextBlock
        {
            Text = heading,
            Classes = { "section-title" },
            Margin = new Thickness(0, titleRow == 0 ? 0 : GridSectionSpacing, 0, GridSectionSpacing)
        };
        Grid.SetColumnSpan(title, grid.ColumnDefinitions.Count);
        AddCell(grid, title, titleRow, NameColumn);
        var headerRow = AddRow(grid);
        AddColumn("Name", NameColumn, new Thickness(RowHorizontalPadding + ItemBorderWidth, 0, 0, 0));
        AddColumn("Status", StatusColumn, default);
        AddColumn("Actions", ActionsColumn, default);
        foreach (var item in items)
        {
            item.AddGridRow(grid, AddRow(grid));
        }

        void AddColumn(string label, int column, Thickness margin)
        {
            var text = new TextBlock
            {
                Text = label, Classes = { "secondary" }, FontWeight = FontWeight.SemiBold, Margin = margin
            };
            AddCell(grid, text, headerRow, column);
        }
    }

    internal void ApplyTileLayout()
    {
        this.DetachLayout();
        this.ContextMenu = this._tileContextMenu;
        this.Child = this.CreateTile();
    }

    private void AddGridRow(Grid grid, int row)
    {
        this.DetachLayout();
        this.ClearValue(ContextMenuProperty);
        this.Child = this._rowNavigation;
        this.Width = double.NaN;
        this.CornerRadius = new CornerRadius(RowCornerRadius);
        this._heading.Margin = default;
        this._navigation.Content = this._heading;
        this._gridName.Margin = new Thickness(RowHorizontalPadding + ItemBorderWidth, RowVerticalPadding, 0, RowVerticalPadding);
        if (this._gridBrowser is not null)
        {
            Grid.SetColumn(this._gridBrowser, 1);
            this._gridName.Children.Add(this._gridBrowser);
        }

        this._gridName.Children.Add(this._navigation);
        this._navigation.Padding = new Thickness(0, RowTitleVerticalPadding);
        this._navigation.VerticalContentAlignment = VerticalAlignment.Center;
        this._status.VerticalAlignment = VerticalAlignment.Center;
        this._status.Margin = new Thickness(0, RowVerticalPadding);
        this._status.IsHitTestVisible = false;
        this._rowActions.VerticalAlignment = VerticalAlignment.Center;
        this._rowActions.Margin = new Thickness(
            0,
            RowVerticalPadding,
            RowHorizontalPadding + ItemBorderWidth,
            RowVerticalPadding
        );
        // Draw the row surface behind its cells so they all participate in the section's column layout.
        Grid.SetColumnSpan(this, grid.ColumnDefinitions.Count);
        AddCell(grid, this, row, NameColumn);
        AddCell(grid, this._gridName, row, NameColumn);
        AddCell(grid, this._status, row, StatusColumn);
        AddCell(grid, this._rowActions, row, ActionsColumn);
    }

    private void DetachLayout()
    {
        // Keep the actual controls across layouts, including any command currently awaiting completion.
        if (this.Child is Panel previous)
        {
            previous.Children.Clear();
        }

        this.Child = null;
        this.Classes.Remove("name-hover");
        this._gridName.Children.Clear();
        this._navigation.Content = null;
        this._tileContent.Children.Clear();
        this._tileHeading.Children.Remove(this._heading);
    }

    private Grid CreateTile()
    {
        this.Width = TileWidth;
        this.ClearValue(CornerRadiusProperty);
        this._tileHeading.Margin = new Thickness(0, 0, TileMenuSpace, 0);
        this._tileHeading.HorizontalAlignment = HorizontalAlignment.Left;
        this._navigation.VerticalContentAlignment = VerticalAlignment.Top;
        this._tileHeading.Children.Insert(0, this._heading);
        this._tileContent.Children.Add(this._tileHeading);
        this._status.ClearValue(VerticalAlignmentProperty);
        this._status.ClearValue(MarginProperty);
        this._status.ClearValue(IsHitTestVisibleProperty);
        this._tileContent.Children.Add(this._status);
        this._navigation.Content = this._tileContent;
        this._navigation.Padding = new Thickness(
            TilePadding,
            TilePadding,
            TilePadding,
            this._commands is null ? TilePadding : TilePadding + TileCommandSpace
        );
        Grid.SetColumn(this._menu, 0);
        this._menu.VerticalAlignment = VerticalAlignment.Top;
        this._menu.Margin = new Thickness(0, TileMenuInset, TileMenuInset, 0);
        var tile = new Grid { Children = { this._navigation, this._menu } };
        if (this._commands is not null)
        {
            this._commands.HorizontalAlignment = HorizontalAlignment.Left;
            this._commands.VerticalAlignment = VerticalAlignment.Bottom;
            this._commands.Margin = new Thickness(TilePadding, 0, TilePadding, TileCommandBottomInset);
            tile.Children.Add(this._commands);
        }

        return tile;
    }

    private static int AddRow(Grid grid)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        return row;
    }

    private static void AddCell(Grid grid, Control control, int row, int column)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }
}