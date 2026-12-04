using Avalonia.Controls;
using Avalonia.Input;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class CatalogDragDrop(CatalogStore catalog, Func<bool, string, string?, CatalogDropPosition, Task> move)
{
    private const double NestingZoneStart = 0.25;
    private const double NestingZoneEnd = 0.75;
    private const double RowMidpoint = 0.5;
    private const string DropBeforeClass = "drop-before";
    private const string DropIntoClass = "drop-into";
    private const string DropAfterClass = "drop-after";

    private DragItem? _drag;
    private Border? _highlightedTarget;
    private CatalogDropPosition? _highlightedPosition;

    internal static bool CanDrop(CatalogStore store, bool group, string source, string? destination, CatalogDropPosition position)
    {
        var owner = store.GetGroupFile(source);
        if (group && StringComparer.OrdinalIgnoreCase.Equals(owner?.RootId, source))
        {
            return store.CanReorderGroupFile(source, destination, position);
        }

        return owner?.RegistrationId == store.GetGroupFile(destination)?.RegistrationId && owner?.RootId != source && CanDrop(
            store.GetDocumentCatalog(source),
            group,
            source,
            destination,
            position,
            owner?.RootId
        );
    }

    internal static bool CanDrop(
        Catalog snapshot,
        bool group,
        string source,
        string? destination,
        CatalogDropPosition position,
        string? linkedRootId = null)
    {
        try
        {
            var candidate = CatalogEdits.MoveRelative(snapshot, group, source, destination, position);
            CatalogValidation.Validate(candidate, allowQualifiedIds: true, allowSourcePaths: true);
            return !ReferenceEquals(snapshot, candidate) && (linkedRootId is null ||
                                                             (candidate.Groups.Count(static item
                                                                 => item.GroupBehavior?.GroupId is null
                                                             ) == 1 && candidate.Applications.All(static item
                                                                 => item.GroupBehavior?.GroupId is not null
                                                             )));
        }
        catch (Exception exception) when (exception is CatalogValidationException or ArgumentException or KeyNotFoundException)
        {
            return false;
        }
    }

    internal Button Handle(string id, bool group, string name)
    {
        var handle = new Button
        {
            Content = InterfaceIcon.Create("Grip"),
            Classes = { "drag-handle" },
            Focusable = false,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(handle, "Drag");
        DesktopApp.SetCommandHint(handle, $"Drag to move or reorder {name}.");
        handle.AddHandler(
            InputElement.PointerPressedEvent,
            async (_, args) =>
            {
                if (!args.GetCurrentPoint(handle).Properties.IsLeftButtonPressed || this._drag is not null)
                {
                    return;
                }

                args.Handled = true;
                this._drag = new(id, group);
                try
                {
                    var transfer = new DataTransfer();
                    transfer.Add(DataTransferItem.CreateText(id));
                    await DragDrop.DoDragDropAsync(args, transfer, DragDropEffects.Move);
                }
                finally
                {
                    this._drag = null;
                    this.UpdateHighlight(null, null);
                }
            },
            Avalonia.Interactivity.RoutingStrategies.Tunnel
        );
        return handle;
    }

    internal void Target(Border surface, string? id, bool group)
    {
        Catalog? lastCatalog = null;
        DragItem? lastDrag = null;
        CatalogDropPosition? lastPosition = null;
        var lastAllowed = false;
        DragDrop.SetAllowDrop(surface, true);
        DragDrop.AddDragOverHandler(
            surface,
            (_, args) =>
            {
                var position = Resolve(args);
                this.UpdateHighlight(surface, position);
                args.DragEffects = position is not null ? DragDropEffects.Move : DragDropEffects.None;
                args.Handled = true;
            }
        );
        DragDrop.AddDragLeaveHandler(
            surface,
            (_, _) =>
            {
                if (ReferenceEquals(this._highlightedTarget, surface))
                {
                    this.UpdateHighlight(null, null);
                }
            }
        );
        DragDrop.AddDropHandler(
            surface,
            async (_, args) =>
            {
                var position = Resolve(args);
                this.UpdateHighlight(null, null);
                args.DragEffects = position is not null ? DragDropEffects.Move : DragDropEffects.None;
                args.Handled = true;
                if (this._drag is { } source && position is { } accepted)
                {
                    await move(source.Group, source.Id, id, accepted);
                }
            }
        );

        CatalogDropPosition? Resolve(DragEventArgs args)
        {
            if (this._drag is not { } source || Position(args, source) is not { } position)
            {
                return null;
            }

            var snapshot = catalog.Current;
            if (!ReferenceEquals(lastCatalog, snapshot) || !ReferenceEquals(lastDrag, source) || lastPosition != position)
            {
                lastAllowed = CanDrop(catalog, source.Group, source.Id, id, position);
                lastCatalog = snapshot;
                lastDrag = source;
                lastPosition = position;
            }

            return lastAllowed ? position : null;
        }

        CatalogDropPosition? Position(DragEventArgs args, DragItem source)
        {
            if (id is null)
            {
                return CatalogDropPosition.Into;
            }

            if (source.Group == group && StringComparer.OrdinalIgnoreCase.Equals(source.Id, id))
            {
                return null;
            }

            var offset = args.GetPosition(surface).Y / Math.Max(1, surface.Bounds.Height);
            var siblingPosition = offset < RowMidpoint ? CatalogDropPosition.Before : CatalogDropPosition.After;
            if (group && (!source.Group || (offset is >= NestingZoneStart and <= NestingZoneEnd &&
                                            !catalog.CanReorderGroupFile(source.Id, id, siblingPosition))))
            {
                return CatalogDropPosition.Into;
            }

            if (!source.Group && !group || source.Group && group)
            {
                return siblingPosition;
            }

            return null;
        }
    }

    private void UpdateHighlight(Border? target, CatalogDropPosition? position)
    {
        if (position is null)
        {
            target = null;
        }

        if (ReferenceEquals(this._highlightedTarget, target) && this._highlightedPosition == position)
        {
            return;
        }

        this._highlightedTarget?.Classes.Remove(DropBeforeClass);
        this._highlightedTarget?.Classes.Remove(DropIntoClass);
        this._highlightedTarget?.Classes.Remove(DropAfterClass);
        this._highlightedTarget = target;
        this._highlightedPosition = position;
        target?.Classes.Set(DropBeforeClass, position == CatalogDropPosition.Before);
        target?.Classes.Set(DropIntoClass, position == CatalogDropPosition.Into);
        target?.Classes.Set(DropAfterClass, position == CatalogDropPosition.After);
    }

    private sealed record DragItem(string Id, bool Group);
}