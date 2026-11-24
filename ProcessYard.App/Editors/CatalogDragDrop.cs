using Avalonia.Controls;
using Avalonia.Input;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class CatalogDragDrop(CatalogStore catalog, Func<bool, string, string?, CatalogDropPosition, Task> move)
{
    private DragItem? _drag;

    internal static bool CanDrop(CatalogStore store, bool group, string source, string? destination, CatalogDropPosition position)
    {
        var owner = store.GetGroupFile(source);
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
                }
            },
            Avalonia.Interactivity.RoutingStrategies.Tunnel
        );
        return handle;
    }

    internal void Target(Control surface, string? id, bool group)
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
                args.DragEffects = Resolve(args) is not null ? DragDropEffects.Move : DragDropEffects.None;
                args.Handled = true;
            }
        );
        DragDrop.AddDropHandler(
            surface,
            async (_, args) =>
            {
                var position = Resolve(args);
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
            if (group && (!source.Group || offset is >= 0.25 and <= 0.75))
            {
                return CatalogDropPosition.Into;
            }

            if (!source.Group && !group || source.Group && group)
            {
                return offset < 0.5 ? CatalogDropPosition.Before : CatalogDropPosition.After;
            }

            return null;
        }
    }

    private sealed record DragItem(string Id, bool Group);
}