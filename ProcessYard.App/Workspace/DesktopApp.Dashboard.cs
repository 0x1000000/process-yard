using Avalonia;
using Microsoft.Extensions.Logging;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ProcessYard.App.Actions;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Actions.Models;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Editors;
using ProcessYard.App.Output;
using ProcessYard.App.Settings;
using ProcessYard.Core;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using ProcessYard.Core.Validation;
using ProcessYard.Windows.Processes;

namespace ProcessYard.App.Workspace;

internal sealed partial class DesktopApp
{
    private const double TreeActionIconSize = 16;
    private const double TreeActionPadding = 5;
    private const double TreeMenuLeftMargin = 6;
    private const double StartupPrefixMinWidth = 16;
    private const double CatalogItemIconSize = 24;

    private Control BuildDashboard(
        Window window,
        CatalogStore? store,
        ManagedApplications? applications,
        (object Key, string Id)? selection = null,
        IReadOnlySet<object>? expandedGroups = null)
    {
        const double minimumWorkspaceWidth = 944;
        const double minimumGridWorkspaceWidth = 1120;
        const double splitterWidth = 5;
        const int elapsedRefreshIntervalSeconds = 1;
        this._applyOverviewViewMode = null;
        var catalog = store?.Current;
        var dashboard = new Grid { ColumnDefinitions = new("294,Auto,*") };
        var navigation = new StackPanel { Spacing = 1 };
        var details = new StackPanel { Spacing = 8 };
        var detailPage = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 8, Margin = new Thickness(22, 14) };
        detailPage.Children.Add(details);
        var workspaceMinWidth = minimumWorkspaceWidth;
        var workspaceContent = new Border { Child = detailPage, Width = minimumWorkspaceWidth };
        var workspace = new ScrollViewer
        {
            Name = "DashboardWorkspace",
            Content = workspaceContent,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AllowAutoHide = false
        };
        // Size the whole scrollable surface in physical pixels so its margins cannot round past the viewport.
        workspace.LayoutUpdated += (_, _) =>
        {
            var scale = window.RenderScaling;
            var viewportWidth = Math.Floor(workspace.Viewport.Width * scale) / scale;
            workspaceContent.Width = Math.Max(workspaceMinWidth, viewportWidth);
        };
        var choices = new Dictionary<object, Control>();
        var expanders = new Dictionary<object, Panel>();
        var rootKey = new object();
        var groupCounts = catalog is not null && applications is not null
            ? GroupCounters.Build(catalog, [])
            : System.Collections.Immutable.ImmutableDictionary<string, GroupCounters>.Empty;
        var visibleCounts = new Dictionary<string, GroupCounterIndicators>(StringComparer.OrdinalIgnoreCase);
        var refreshFolderActions = new List<Action>();
        Dictionary<CatalogActionSubject, LifecycleAvailability>? lifecycleRefresh = null;
        var activeLifecycleUpdates = new List<Action>();
        var visibleStatuses = new Dictionary<string, Action<RunSnapshot?>>(StringComparer.OrdinalIgnoreCase);
        var catalogColumn = dashboard.ColumnDefinitions[0];
        catalogColumn.Width = new GridLength(this._preferences.NavigationWidth);
        catalogColumn.MinWidth = DesktopLayoutLimits.MinNavigationWidth;
        catalogColumn.MaxWidth = DesktopLayoutLimits.MaxNavigationWidth;
        var sidebar = new DockPanel();
        var title = new TextBlock { Text = "Applications", Classes = { "section-title" }, Margin = new Thickness(16, 18, 12, 8) };
        DockPanel.SetDock(title, Dock.Top);
        sidebar.Children.Add(title);
        sidebar.Children.Add(
            new ScrollViewer
            {
                Name = "CatalogTreeScroll", Content = navigation, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        );
        dashboard.Children.Add(new Border { Name = "ApplicationCatalog", Classes = { "catalog" }, Child = sidebar });
        var splitter = new GridSplitter
        {
            Width = splitterWidth,
            Classes = { "catalog-divider" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        splitter.DragCompleted += (_, _) => this._preferences = this._preferences with
        {
            NavigationWidth = Math.Clamp(
                catalogColumn.ActualWidth,
                DesktopLayoutLimits.MinNavigationWidth,
                DesktopLayoutLimits.MaxNavigationWidth
            )
        };
        Grid.SetColumn(splitter, 1);
        dashboard.Children.Add(splitter);
        Grid.SetColumn(workspace, 2);
        dashboard.Children.Add(workspace);

        var entries = catalog is not null && applications is not null ? applications.List(catalog) : [];
        var rootSummary = new GroupCounterIndicators();
        GroupCounterIndicators? visibleRoot = null;
        GroupCounters? rootCounts = null;
        const string rootName = "All applications";
        const string deleteGroupLabel = "Delete group";
        var rootHeader = CatalogChoice(
            CatalogRowLabel(InterfaceIcon.Create("Element4"), CatalogName(rootName), rootSummary),
            () => ShowGroup(null),
            rootName
        );
        DesktopApp.SetCommandHint(rootHeader, $"Open {rootName} to see top-level apps and groups and their run status.");
        var dragDrop = store is null
            ? null
            : new CatalogDragDrop(
                store,
                (group, source, destination, position) => ChangeCatalogAsync(()
                    => group && store.CanReorderGroupFile(source, destination, position)
                        ? store.ReorderGroupFileAsync(source, destination, position)
                        : store.CommitAsync(
                            source,
                            document => CatalogEdits.MoveRelative(document, group, source, destination, position)
                        )
                )
            );
        var rootRow = CatalogRow(
            rootKey,
            rootHeader,
            0,
            name: rootName,
            menu: store is null ? null : GroupMenu(null),
            lifecycleActions: catalog is null || applications is null ? null : FolderActions(null, rootName)
        );
        dragDrop?.Target(rootRow, null, group: true);
        navigation.Children.Add(rootRow);
        if (startupError is { } error)
        {
            details.Children.Add(DesktopApp.Text(error));
        }

        if (logging?.Failure is { } loggingError)
        {
            details.Children.Add(DesktopApp.Text(loggingError));
        }

        if (catalog is null || applications is null)
        {
            rootHeader.IsEnabled = false;
            DesktopApp.SetCommandHint(
                rootHeader,
                "The application catalog is unavailable. See the error in the Apps pane for details."
            );
            return dashboard;
        }

        dashboard.AttachedToVisualTree += (_, _) =>
        {
            applications.CatalogChanged += OnCatalogChanged;
            if (!ReferenceEquals(catalog, store!.Current))
            {
                OnCatalogChanged();
            }
        };
        dashboard.DetachedFromVisualTree += (_, _) => applications.CatalogChanged -= OnCatalogChanged;

        var icons = new Dictionary<string, Avalonia.Media.Imaging.WriteableBitmap?>(StringComparer.OrdinalIgnoreCase);
        var counterLabels = new Dictionary<string, GroupCounterIndicators>(StringComparer.OrdinalIgnoreCase);
        var rowUpdates = new Dictionary<string, (bool RunApplication, Action<RunSnapshot?> Update)>(
            StringComparer.OrdinalIgnoreCase
        );
        var liveStatuses = new Dictionary<string, RunSnapshot>(StringComparer.OrdinalIgnoreCase);
        AddChildren(navigation, null);
        if (owner?.Runtime is not null)
        {
            CancellationTokenSource? observation = null;
            var elapsedRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(elapsedRefreshIntervalSeconds) };
            elapsedRefresh.Tick += (_, _) =>
            {
                foreach (var (id, snapshot) in liveStatuses)
                {
                    rowUpdates[id].Update(snapshot);
                    if (visibleStatuses.TryGetValue(id, out var updateStatus))
                    {
                        updateStatus(snapshot);
                    }
                }
            };
            dashboard.AttachedToVisualTree += async (_, _) =>
            {
                elapsedRefresh.Start();
                using var subscription = new CancellationTokenSource();
                observation = subscription;
                var token = subscription.Token;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var change = applications.WaitForRuntimeChangeAsync(token);
                        lifecycleRefresh = new();
                        try
                        {
                            RefreshCounters();
                        }
                        finally
                        {
                            lifecycleRefresh = null;
                        }

                        await change;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                finally
                {
                    if (ReferenceEquals(observation, subscription))
                    {
                        observation = null;
                    }
                }
            };
            dashboard.DetachedFromVisualTree += (_, _) =>
            {
                elapsedRefresh.Stop();
                observation?.Cancel();
            };

            void RefreshCounters()
            {
                var states = new List<RunSnapshot>(entries.Length);
                foreach (var (id, (runApplication, update)) in rowUpdates)
                {
                    var state = applications.ReadRuntime(id);
                    lifecycleRefresh?.TryAdd(CatalogActionSubject.Entry(id), LifecycleAvailability.ForEntry(state));
                    update(state);
                    if (state is not null && RuntimeStatusLabels.HasLiveElapsedTime(state, runApplication))
                    {
                        liveStatuses[id] = state;
                    }
                    else
                    {
                        liveStatuses.Remove(id);
                    }

                    if (visibleStatuses.TryGetValue(id, out var updateStatus))
                    {
                        updateStatus(state);
                    }

                    if (state is not null)
                    {
                        states.Add(state);
                    }
                }

                foreach (var refresh in activeLifecycleUpdates)
                {
                    refresh();
                }

                var groups = GroupCounters.Build(catalog, states, out var root);
                groupCounts = groups;
                rootCounts = root;
                rootSummary.Update(root);
                visibleRoot?.Update(root);
                foreach (var (id, counts) in groups)
                {
                    counterLabels[id].Update(counts);
                    if (visibleCounts.TryGetValue(id, out var counter))
                    {
                        counter.Update(counts);
                    }
                }

                foreach (var refresh in refreshFolderActions)
                {
                    refresh();
                }
            }
        }

        if (selection is { Key: var selectionKey })
        {
            var selected = entries.FirstOrDefault(row => Equals(ManagedApplications.SelectionKey(row.Occurrence), selectionKey));
            var group = catalog.Groups.FirstOrDefault(item => Equals(ManagedApplications.SelectionKey(item), selectionKey));
            if (selected is { } row)
            {
                ShowDetails(row.Occurrence, row.Target);
            }
            else
            {
                ShowGroup(group);
            }
        }
        else
        {
            ShowGroup(null);
        }

        return dashboard;

        void OnCatalogChanged() => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(this.Navigation.Dashboard, dashboard) && !ReferenceEquals(catalog, store!.Current))
                {
                    var expanded = expanders.Where(static pair => pair.Value.IsVisible)
                        .Select(static pair => pair.Key)
                        .ToHashSet();
                    this.Navigation.SetDashboard(this.BuildDashboard(window, store, applications, selection, expanded));
                }
            }
        );

        IEnumerable<Group> Groups(string? groupId) => catalog!.Groups.Where(group
            => StringComparer.OrdinalIgnoreCase.Equals(group.GroupBehavior?.GroupId, groupId)
        );

        IEnumerable<ManagedApplicationRow> Entries(string? groupId) => entries.Where(row
            => StringComparer.OrdinalIgnoreCase.Equals(row.Occurrence.GroupBehavior?.GroupId, groupId)
        );

        CountedLabel GroupTitle(Group group) => new(group.Name, groupCounts[group.Id].Rows);

        ((Group Group, Control Prefix)[] Groups, (ManagedApplicationRow Row, Control Prefix)[] Apps) ChildrenWithPrefixes(
            string? groupId)
        {
            var sequence = 0;
            // Folder startup visits groups before entries.
            var groups = Groups(groupId)
                .Select(group => (group, StartupPrefix(group.GroupBehavior, ref sequence, isGroup: true)))
                .ToArray();
            var apps = Entries(groupId)
                .Select(row => (row, StartupPrefix(row.Occurrence.GroupBehavior, ref sequence, isGroup: false)))
                .ToArray();
            return (groups, apps);
        }

        void AddChildren(StackPanel parent, string? groupId, int depth = 0)
        {
            var (groups, apps) = ChildrenWithPrefixes(groupId);
            foreach (var ((entry, target), prefix) in apps)
            {
                var name = target.Name ?? CatalogIds.Local(target.Id);
                var status = new TextBlock { Classes = { "secondary" }, VerticalAlignment = VerticalAlignment.Center };
                var statusGlyph = InterfaceIcon.Create("Stop");
                statusGlyph.Classes.Add("tree-status-icon");
                var statusLine = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent,
                    Children = { statusGlyph, status }
                };
                var browser = AppUrlButton(entry, target);
                var choice = CatalogChoice(
                    CatalogRowLabel(AppIcon(entry, target), WithAppUrl(CatalogName(name), browser), statusLine),
                    () => ShowDetails(entry, target),
                    name
                );
                var updateGlyph = StatusGlyphUpdater(statusGlyph, status);
                var lifecycle = owner?.Runtime is { } runtime
                    ? LifecycleActions(
                        name,
                        target.RunApplication ? "Start" : "Run",
                        runtime,
                        CatalogActionSubject.Entry(entry.Id)
                    )
                    : default;
                rowUpdates.Add(
                    entry.Id,
                    (target.RunApplication, snapshot =>
                    {
                        updateGlyph(ShowStatus(status, snapshot, target.RunApplication, owner?.Runtime));
                        lifecycle.Update?.Invoke(LifecycleAvailability.ForEntry(snapshot));
                        SetAppUrlVisibility(browser, snapshot);
                        var state = RuntimeStatusLabels.GetLabel(snapshot?.State ?? ProcessState.Stopped);
                        var description = target.RunApplication && state != status.Text
                            ? $"{name}, {state}, {status.Text}"
                            : $"{name}, {status.Text}";
                        if (Avalonia.Automation.AutomationProperties.GetName(choice) != description)
                        {
                            Avalonia.Automation.AutomationProperties.SetName(choice, description);
                        }

                        var statusHint = $"Runtime status for {name}: {StatusHint(status, snapshot, target.RunApplication)}";
                        DesktopApp.SetCommandHint(statusLine, statusHint);
                        DesktopApp.SetCommandHint(choice, $"Open controls, runtime status, and output for {name}. {statusHint}");
                    })
                );
                rowUpdates[entry.Id].Update(applications!.ReadRuntime(entry.Id));
                parent.Children.Add(
                    CatalogRow(
                        ManagedApplications.SelectionKey(entry),
                        choice,
                        depth,
                        entry.Id,
                        name,
                        EntryMenu(entry, target),
                        lifecycleActions: lifecycle.Panel,
                        prefix: prefix
                    )
                );
            }

            foreach (var (group, prefix) in groups)
            {
                if (groupId is null)
                {
                    parent.Children.Add(new Border { Classes = { "tree-group-divider" }, IsHitTestVisible = false });
                }

                var key = ManagedApplications.SelectionKey(group);
                var title = GroupTitle(group);
                var children = new StackPanel { Spacing = 1, IsVisible = expandedGroups?.Contains(key) == true };
                expanders.Add(key, children);
                var counters = new GroupCounterIndicators();
                counterLabels.Add(group.Id, counters);
                var choice = CatalogChoice(
                    CatalogRowLabel(InterfaceIcon.Create(GroupIcon(group)), title, counters),
                    () =>
                    {
                        if (Equals(selection?.Key, key))
                        {
                            children.IsVisible = true;
                        }
                        else
                        {
                            ShowGroup(group);
                        }
                    },
                    title.Caption
                );
                DesktopApp.SetCommandHint(
                    choice,
                    $"Open the overview for {group.Name}. Select {group.Name} again to expand its entries in the tree."
                );
                var disclosure = new Button { Classes = { "tree-action" } };
                UpdateDisclosure();
                disclosure.Click += (_, _) => { children.IsVisible = !children.IsVisible; };
                children.PropertyChanged += (_, args) =>
                {
                    if (args.Property == Visual.IsVisibleProperty)
                    {
                        UpdateDisclosure();
                    }
                };
                parent.Children.Add(
                    CatalogRow(
                        key,
                        choice,
                        depth,
                        group.Id,
                        group.Name,
                        GroupMenu(group),
                        disclosure,
                        true,
                        FolderActions(group.Id, group.Name),
                        prefix
                    )
                );
                parent.Children.Add(children);
                AddChildren(children, group.Id, depth + 1);

                void UpdateDisclosure()
                {
                    disclosure.Content = InterfaceIcon.Create(children.IsVisible ? "ChevronDown" : "ChevronRight");
                    var action = children.IsVisible ? "Collapse" : "Expand";
                    Avalonia.Automation.AutomationProperties.SetName(disclosure, $"{action} {group.Name}");
                    DesktopApp.SetCommandHint(
                        disclosure,
                        children.IsVisible
                            ? $"Hide the entries under {group.Name} in the tree."
                            : $"Show the entries under {group.Name} in the tree."
                    );
                }
            }
        }

        static Control StartupPrefix(Placement? placement, ref int sequence, bool isGroup)
        {
            if (placement?.IncludeInFolderActions == false)
            {
                return PrefixIcon(
                    "ExcludedPlacement",
                    "Excluded from folder actions",
                    isGroup
                        ? "Parent group actions skip this group. Stop All can still stop its running apps."
                        : "Group Start and Restart skip this item. Group Stop can still stop it if it is running."
                );
            }

            if (placement?.AllowParallelStart == true)
            {
                return PrefixIcon(
                    "ParallelPlacement",
                    "Parallel startup",
                    "This item can start alongside other items in its folder."
                );
            }

            var number = (++sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var label = new TextBlock
            {
                Text = number,
                Classes = { "secondary" },
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            return WithHint(label, $"Starts at position {number} in this folder's sequential startup order.");
        }

        static Control PrefixIcon(string key, string label, string hint)
        {
            var icon = InterfaceIcon.Create(key);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            Avalonia.Automation.AutomationProperties.SetName(icon, label);
            return WithHint(icon, hint);
        }

        static Control WithHint(Control prefix, string hint)
        {
            var target = new Border { Background = Brushes.Transparent, Child = prefix };
            DesktopApp.SetCommandHint(target, hint);
            return target;
        }

        Border CatalogRow(
            object key,
            Button choice,
            int depth,
            string? id = null,
            string? name = null,
            ContextMenu? menu = null,
            Button? disclosure = null,
            bool group = false,
            Control? lifecycleActions = null,
            Control? prefix = null)
        {
            const double disclosureWidth = 26;
            const double indentWidth = 16;
            var content = new Grid
            {
                ColumnDefinitions = new("26,Auto,*,Auto,Auto,Auto"), Margin = new Thickness(4 + depth * indentWidth, 0, 4, 0)
            };
            if (disclosure is not null)
            {
                disclosure.Width = disclosureWidth;
                content.Children.Add(disclosure);
            }

            content.ColumnDefinitions[1].MinWidth = StartupPrefixMinWidth;
            if (prefix is not null)
            {
                Grid.SetColumn(prefix, 1);
                content.Children.Add(prefix);
            }

            Grid.SetColumn(choice, 2);
            content.Children.Add(choice);
            if (lifecycleActions is not null)
            {
                Grid.SetColumn(lifecycleActions, 3);
                content.Children.Add(lifecycleActions);
            }

            if (menu is not null)
            {
                var actions = MenuButton($"More actions for {name}", menu, compact: true);
                actions.Margin = new Thickness(TreeMenuLeftMargin, 0, 0, 0);
                Grid.SetColumn(actions, 4);
                content.Children.Add(actions);
            }

            if (dragDrop is not null && id is not null)
            {
                var grip = dragDrop.Handle(id, group, name ?? id);
                Grid.SetColumn(grip, 5);
                content.Children.Add(grip);
            }

            var row = new Border { Child = content, Classes = { "tree-row" } };
            if (menu is not null)
            {
                row.ContextMenu = menu;
                menu.Opened += (_, _) => row.Classes.Add("menu-open");
                menu.Closed += (_, _) => row.Classes.Remove("menu-open");
            }

            if (id is not null)
            {
                dragDrop?.Target(row, id, group);
            }

            choices.Add(key, row);
            return row;
        }

        LifecycleAvailability ReadLifecycle(CatalogActionSubject subject)
        {
            if (lifecycleRefresh?.TryGetValue(subject, out var cached) == true)
            {
                return cached;
            }

            var counts = owner?.Runtime is { } runtime ? new CatalogActionService(runtime).DescribeLifecycle(subject) : default;
            lifecycleRefresh?.TryAdd(subject, counts);
            return counts;
        }

        Control? FolderActions(string? id, string name)
        {
            if (owner?.Runtime is not { } runtime)
            {
                return null;
            }

            var actions = LifecycleActions(name, "Start", runtime, CatalogActionSubject.Folder(id));
            refreshFolderActions.Add(() => actions.Update(ReadAvailability()));
            return actions.Panel;

            LifecycleAvailability ReadAvailability() => ReadLifecycle(CatalogActionSubject.Folder(id));
        }

        void AddHeaderLifecycle(
            Panel panel,
            RuntimeManager runtime,
            CatalogActionSubject subject,
            string startLabel,
            string subjectName,
            bool separateFollowing = false)
        {
            var service = new CatalogActionService(runtime);
            var buttons = new Dictionary<CatalogActionId, (Button Button, CountedLabel Label)>();
            foreach (var action in CatalogActionService.Describe(ReadLifecycle(subject), startLabel))
            {
                var id = action.Id;
                var button = Command(
                    action.Label,
                    () => service.ExecuteLifecycleAsync(subject, id, CancellationToken.None),
                    hint: () => CatalogActionService.LifecycleHint(
                        action with { Count = CatalogActionService.CountFor(ReadLifecycle(subject), id) },
                        subject.IsEntry,
                        subjectName
                    )
                );
                var (icon, brush) = LifecycleResources(action.Appearance);
                var glyph = InterfaceIcon.Create(icon);
                glyph.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension(brush));
                var label = new CountedLabel(action.Label, action.Count);
                button.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 4, Children = { TreeActionIcon(glyph), label }
                };
                buttons.Add(id, (button, label));
                panel.Children.Add(button);
            }

            var divider = separateFollowing ? CreateActionDivider() : null;
            if (divider is not null)
            {
                panel.Children.Add(divider);
            }

            Refresh();
            activeLifecycleUpdates.Add(Refresh);

            void Refresh()
            {
                var hasVisibleActions = false;
                foreach (var action in CatalogActionService.Describe(ReadLifecycle(subject), startLabel))
                {
                    var (button, label) = buttons[action.Id];
                    button.IsVisible = action.Count > 0;
                    hasVisibleActions |= button.IsVisible;
                    label.SetCount(action.Count);
                    Avalonia.Automation.AutomationProperties.SetName(button, action.CountLabel);
                }

                if (divider is not null)
                {
                    divider.IsVisible = hasVisibleActions;
                }
            }
        }

        (StackPanel Panel, Action<LifecycleAvailability> Update) LifecycleActions(
            string name,
            string startLabel,
            RuntimeManager runtime,
            CatalogActionSubject subject)
        {
            const double buttonSpacing = 4;
            var service = new CatalogActionService(runtime);
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = buttonSpacing, VerticalAlignment = VerticalAlignment.Center
            };
            var buttons = new Dictionary<CatalogActionId, (Button Button, TextBlock Count)>();
            foreach (var action in CatalogActionService.Describe(ReadLifecycle(subject), startLabel))
            {
                var id = action.Id;
                var (icon, brush) = LifecycleResources(action.Appearance);
                var glyph = InterfaceIcon.Create(icon);
                glyph.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension(brush));
                var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Classes = { "secondary" } };
                var button = Command(
                    $"{action.Label} {name}",
                    () => service.ExecuteLifecycleAsync(subject, id, CancellationToken.None),
                    hint: () => CatalogActionService.LifecycleHint(
                        action with { Count = CatalogActionService.CountFor(ReadLifecycle(subject), id) },
                        subject.IsEntry,
                        name
                    )
                );
                button.Padding = new Thickness(TreeActionPadding);
                button.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = buttonSpacing, Children = { TreeActionIcon(glyph), count }
                };
                buttons.Add(id, (button, count));
                panel.Children.Add(button);
            }

            Update(service.DescribeLifecycle(subject));
            return (panel, Update);

            void Update(LifecycleAvailability counts)
            {
                foreach (var action in CatalogActionService.Describe(counts, startLabel))
                {
                    var (button, count) = buttons[action.Id];
                    button.IsVisible = action.Count > 0;
                    count.Text = action.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Avalonia.Automation.AutomationProperties.SetName(
                        button,
                        FormattableString.Invariant($"{action.Label} {name} ({action.Count})")
                    );
                }
            }
        }

        static TextBlock CatalogName(string name) => new()
        {
            Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };

        static DockPanel CatalogRowLabel(Control icon, Control title, Control status)
        {
            const double iconSpacing = 8;
            var glyph = new Viewbox
            {
                Width = CatalogItemIconSize,
                Height = CatalogItemIconSize,
                Margin = new Thickness(0, 0, iconSpacing, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = icon
            };
            return new DockPanel { Children = { glyph, new CatalogRowSummary(title, status) } };
        }

        static Button CatalogChoice(Control label, Action choose, string name)
        {
            var choice = new Button { Content = label, Classes = { "catalog-choice", "tree-choice" } };
            Avalonia.Automation.AutomationProperties.SetName(choice, name);
            DesktopApp.SetCommandHint(choice, $"Show details for {name}.");
            choice.Click += (_, _) => choose();
            return choice;
        }

        Control AppIcon(Entry entry, Entry target)
        {
            if (entry.TargetId is not null)
            {
                return InterfaceIcon.Create("Link");
            }

            if (!icons.TryGetValue(target.Id, out var icon))
            {
                icon = LoadIcon(target.RunApplication ? target.LaunchStep?.Executable : null);
                icons.Add(target.Id, icon);
            }

            return icon is null
                ? InterfaceIcon.Create(target.RunApplication ? "Monitor" : "Code")
                : new Image { Source = icon, Width = 18, Height = 18 };
        }

        void Select(object? key, string? id)
        {
            selection = key is not null && id is not null ? (key, id) : null;
            foreach (var (choiceKey, choice) in choices)
            {
                choice.Classes.Set("selected", Equals(choiceKey, key ?? rootKey));
            }

            visibleStatuses.Clear();
            activeLifecycleUpdates.Clear();
            visibleCounts.Clear();
            visibleRoot = null;
            this._applyOverviewViewMode = null;
            workspaceMinWidth = minimumWorkspaceWidth;
            details.Children.Clear();
            if (detailPage.Children.Count > 1)
            {
                detailPage.Children.RemoveAt(1);
            }
        }

        void ShowGroup(Group? group)
        {
            const double tileSpacing = 10;
            Select(group is null ? null : ManagedApplications.SelectionKey(group), group?.Id);
            if (group is not null)
            {
                var titleRow = DetailTitleRow(
                    group.Name,
                    group.Id,
                    CatalogIds.Local(group.Id),
                    "group ID",
                    $"Local group ID {CatalogIds.Local(group.Id)}. Copy it to get the full ID for automation.",
                    group.GroupBehavior?.GroupId,
                    openUrl: null
                );
                var counter = Counter(group.Id);
                counter.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(counter, 1);
                titleRow.Children.Insert(1, counter);
                details.Children.Add(titleRow);
                if (store?.GetGroupFile(group.Id) is { } source && source.RootId == group.Id)
                {
                    var properties = new StackPanel { Spacing = 4 };
                    var sourceLine = new SelectableTextBlock
                    {
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Inlines = new InlineCollection
                        {
                            new Run(source.Path),
                            new Run(source.Namespace is { } ns ? $"  {ns}" : "") { FontStyle = FontStyle.Italic }
                        }
                    };
                    Avalonia.Automation.AutomationProperties.SetName(
                        sourceLine,
                        source.Namespace is { } displayNamespace ? $"{source.Path}, namespace {displayNamespace}" : source.Path
                    );
                    ToolTip.SetTip(
                        sourceLine,
                        source.Namespace is { } tipNamespace ? $"{source.Path}\nNamespace: {tipNamespace}" : source.Path
                    );
                    properties.Children.Add(sourceLine);
                    details.Children.Add(properties);
                }
            }
            else
            {
                details.Children.Add(PageTitle("All applications"));
                visibleRoot = new GroupCounterIndicators();
                if (rootCounts is not null)
                {
                    visibleRoot.Update(rootCounts);
                }

                details.Children.Add(visibleRoot);
            }

            details.Children.Add(GroupActions(group));

            var overview = new StackPanel { Spacing = 13 };
            var apps = new List<OverviewItem>();
            var (groupRows, appRows) = ChildrenWithPrefixes(group?.Id);
            foreach (var ((entry, target), prefix) in appRows)
            {
                var label = InterfaceIcon.Label(
                    entry.TargetId is null ? "Monitor" : "Link",
                    target.Name ?? CatalogIds.Local(target.Id),
                    iconSize: CatalogItemIconSize
                );
                var title = new Button();
                Avalonia.Automation.AutomationProperties.SetName(title, target.Name ?? CatalogIds.Local(target.Id));
                DesktopApp.SetCommandHint(title, $"Open controls and output for {target.Name ?? CatalogIds.Local(target.Id)}.");
                title.Click += (_, _) =>
                {
                    RevealGroup(entry.GroupBehavior?.GroupId);
                    ShowDetails(entry, target);
                };
                var status = new TextBlock { Classes = { "secondary" } };
                Control cardStatus = status;
                Action<string>? updateGlyph = null;
                if (!target.RunApplication)
                {
                    var glyph = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
                    glyph.Classes.Add("tree-status-icon");
                    cardStatus = new DockPanel { Children = { glyph, status } };
                    updateGlyph = StatusGlyphUpdater(glyph, status);
                }

                var gridBrowser = AppUrlButton(entry, target);
                var tileBrowser = AppUrlButton(entry, target);
                visibleStatuses.Add(entry.Id, UpdateStatus);
                UpdateStatus(applications!.ReadRuntime(entry.Id));

                void UpdateStatus(RunSnapshot? snapshot)
                {
                    SetAppUrlVisibility(gridBrowser, snapshot);
                    SetAppUrlVisibility(tileBrowser, snapshot);
                    var glyph = ShowStatus(status, snapshot, target.RunApplication, owner?.Runtime);
                    if (updateGlyph is not null)
                    {
                        updateGlyph(glyph);
                        var name = target.Name ?? CatalogIds.Local(target.Id);
                        Avalonia.Automation.AutomationProperties.SetName(title, $"{name}, {status.Text}");
                        DesktopApp.SetCommandHint(
                            title,
                            $"Open controls and output for {name}. {StatusHint(status, snapshot, false)}"
                        );
                    }
                }

                Control? commands = null;
                if (owner?.Runtime is { } runtime)
                {
                    var cardActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
                    AddHeaderLifecycle(
                        cardActions,
                        runtime,
                        CatalogActionSubject.Entry(entry.Id),
                        target.RunApplication ? "Start" : "Run",
                        target.Name ?? CatalogIds.Local(target.Id)
                    );
                    commands = cardActions;
                }

                apps.Add(
                    CreateOverviewItem(
                        title,
                        label,
                        cardStatus,
                        prefix,
                        $"More actions for {target.Name ?? CatalogIds.Local(target.Id)}",
                        EntryMenuActions(entry, target),
                        commands,
                        gridBrowser,
                        tileBrowser,
                        registerRefresh: activeLifecycleUpdates.Add
                    )
                );
            }

            var groups = new List<OverviewItem>();
            foreach (var (child, prefix) in groupRows)
            {
                var title = new Button();
                var groupTitle = GroupTitle(child);
                var label = InterfaceIcon.Label(GroupIcon(child), groupTitle, iconSize: CatalogItemIconSize);
                Avalonia.Automation.AutomationProperties.SetName(title, groupTitle.Caption);
                DesktopApp.SetCommandHint(title, $"Show the applications and groups in {child.Name}.");
                title.Click += (_, _) =>
                {
                    RevealGroup(child.Id);
                    ShowGroup(child);
                };
                StackPanel? groupCommands = null;
                if (owner?.Runtime is { } runtime)
                {
                    groupCommands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
                    AddHeaderLifecycle(groupCommands, runtime, CatalogActionSubject.Folder(child.Id), "Start", child.Name);
                }

                groups.Add(
                    CreateOverviewItem(
                        title,
                        label,
                        Counter(child.Id),
                        prefix,
                        $"More actions for {child.Name}",
                        GroupMenuActions(child),
                        commands: groupCommands,
                        registerRefresh: activeLifecycleUpdates.Add
                    )
                );
            }

            if (apps.Count == 0 && groups.Count == 0)
            {
                overview.Children.Add(
                    new Border { Classes = { "card" }, Child = DesktopApp.Text("No applications or groups here yet.") }
                );
            }
            else
            {
                this._applyOverviewViewMode = ApplyViewMode;
                ApplyViewMode(this._preferences.OverviewViewMode);
            }

            var scroll = new ScrollViewer { Content = overview };
            Grid.SetRow(scroll, 1);
            detailPage.Children.Add(scroll);

            GroupCounterIndicators Counter(string id)
            {
                var counter = new GroupCounterIndicators();
                if (groupCounts.TryGetValue(id, out var counts))
                {
                    counter.Update(counts);
                }

                visibleCounts.Add(id, counter);
                return counter;
            }

            void ApplyViewMode(string mode)
            {
                // Release the items from their current panels before attaching them to the new layout.
                foreach (var panel in overview.Children.OfType<Panel>())
                {
                    panel.Children.Clear();
                }

                overview.Children.Clear();
                workspaceMinWidth = mode == OverviewViewModes.Grid ? minimumGridWorkspaceWidth : minimumWorkspaceWidth;
                if (mode == OverviewViewModes.Grid)
                {
                    var grid = OverviewItem.CreateOverviewGrid();
                    OverviewItem.AddGridSection(grid, "Applications", apps);
                    OverviewItem.AddGridSection(grid, "Groups", groups);
                    overview.Children.Add(grid);
                    return;
                }

                AddTileSection("Applications", apps);
                AddTileSection("Groups", groups);
            }

            void AddTileSection(string heading, List<OverviewItem> items)
            {
                if (items.Count == 0)
                {
                    return;
                }

                overview.Children.Add(new TextBlock { Text = heading, Classes = { "section-title" } });
                var panel = new WrapPanel { ItemSpacing = tileSpacing, LineSpacing = tileSpacing };
                foreach (var item in items)
                {
                    item.ApplyTileLayout();
                    panel.Children.Add(item);
                }

                overview.Children.Add(panel);
            }
        }

        void RevealGroup(string? groupId)
        {
            while (groupId is not null &&
                   catalog!.Groups.FirstOrDefault(group => StringComparer.OrdinalIgnoreCase.Equals(group.Id, groupId)) is
                       { } group)
            {
                expanders[ManagedApplications.SelectionKey(group)].IsVisible = true;
                groupId = group.GroupBehavior?.GroupId;
            }
        }

        ContextMenu GroupMenu(Group? group)
            => CreateCatalogMenu(GroupMenuActions(group), isGridOverflow: false, registerRefresh: refreshFolderActions.Add);

        IReadOnlyList<CatalogAction> GroupMenuActions(Group? group)
            => CatalogActionService.GroupMenuActions(group, store, owner?.Runtime, ExecuteCatalogActionAsync, ReadLifecycle);

        Task ExecuteCatalogActionAsync(CatalogActionSubject subject, CatalogActionId id)
            => CatalogActionService.ExecuteAsync(
                store,
                owner?.Runtime,
                subject,
                id,
                new(
                    CreateAsync,
                    RegisterGroupFileAsync,
                    EditAsync,
                    ChangeLinkedGroupAsync,
                    DeleteEntryAsync,
                    DeleteGroupAsync,
                    draft => EditLinkAsync(draft, null),
                    ChangeCatalogAsync,
                    ChooseDestinationAsync,
                    OpenCatalogUrlAsync
                ),
                CancellationToken.None
            );

        Task OpenCatalogUrlAsync(CatalogActionSubject subject)
            => subject is { IsEntry: true, Id: { } id } && store is not null && owner?.Runtime is { } manager
                ? new CatalogActionService(manager).OpenUrlAsync(
                    store,
                    id,
                    window.Launcher.LaunchUriAsync,
                    CancellationToken.None
                )
                : Task.CompletedTask;

        async Task DeleteEntryAsync(string entryId)
        {
            if (store is not null && owner?.Runtime is { } runtime && await CheckGroupSourceAsync(entryId))
            {
                var service = new CatalogActionService(runtime);
                var entry = store.Current.Applications.FirstOrDefault(item
                    => StringComparer.OrdinalIgnoreCase.Equals(item.Id, entryId)
                );
                await ChangeCatalogAsync(() => service.DeleteEntryAsync(
                        store,
                        entryId,
                        message => this.Navigation.Shell.ShowPromptAsync(
                            "Delete definition",
                            DesktopApp.Text(message),
                            "Delete",
                            actionHint: entry is null
                                ? message
                                :
                                entry.TargetId is not null
                                    ?
                                    $"Delete link {CatalogIds.Local(entry.Id)} from the catalog. Its target app is kept."
                                    : $"Delete {entry.Name ?? CatalogIds.Local(entry.Id)} and every catalog link to it."
                        ),
                        CancellationToken.None
                    )
                );
            }
        }

        async Task DeleteGroupAsync(Group group)
        {
            if (owner?.Runtime is not { } runtime)
            {
                return;
            }

            var source = store?.GetGroupFile(group.Id);
            var linkedRoot = source?.RootId == group.Id ? source : null;
            if (linkedRoot is null && !await CheckGroupSourceAsync(group.Id))
            {
                return;
            }

            if (store is not null)
            {
                var service = new CatalogActionService(runtime);
                await ChangeCatalogAsync(() => service.DeleteGroupAsync(
                        store,
                        group.Id,
                        message => this.Navigation.Shell.ShowPromptAsync(
                            deleteGroupLabel,
                            DesktopApp.Text(message),
                            "Delete",
                            actionHint: $"Stop affected apps and remove {group.Name} and its contents." +
                                        (linkedRoot is null ? "" : " The group file stays on disk.")
                        ),
                        CancellationToken.None
                    )
                );
            }
        }

        ContextMenu EntryMenu(Entry entry, Entry target)
            => CreateCatalogMenu(
                EntryMenuActions(entry, target),
                isGridOverflow: false,
                registerRefresh: refreshFolderActions.Add
            );

        IReadOnlyList<CatalogAction> EntryMenuActions(Entry entry, Entry target)
            => CatalogActionService.EntryMenuActions(
                entry,
                target,
                store,
                owner?.Runtime,
                ExecuteCatalogActionAsync,
                rootName,
                ReadLifecycle
            );

        void ShowDetails(Entry entry, Entry target)
        {
            Select(ManagedApplications.SelectionKey(entry), entry.Id);
            var isLink = entry.TargetId is not null;
            var runtime = owner?.Runtime;
            var output = runtime is null ? null : new RuntimeOutputPanel(runtime, entry.Id, target);
            var titleRow = DetailTitleRow(
                target.Name ?? CatalogIds.Local(target.Id),
                entry.Id,
                isLink ? $"{CatalogIds.Local(entry.Id)} > {CatalogIds.Local(target.Id)}" : CatalogIds.Local(entry.Id),
                isLink ? "link ID" : "application ID",
                isLink
                    ? $"Link ID {CatalogIds.Local(entry.Id)} points to application ID {CatalogIds.Local(target.Id)}. Copy the link ID to reference this shortcut."
                    : $"Local application ID {CatalogIds.Local(entry.Id)}. Copy it to get the full ID for automation.",
                entry.GroupBehavior?.GroupId,
                output?.OpenUrlButton
            );
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center
            };
            var detailHeader = new Grid
            {
                ColumnDefinitions = new("*,Auto"), ColumnSpacing = 16, Children = { titleRow, actions }
            };
            Grid.SetColumn(actions, 1);
            details.Children.Add(detailHeader);
            if (target.Description is { } description && !string.IsNullOrWhiteSpace(description))
            {
                var note = DesktopApp.Text(description);
                note.FontSize = 12;
                note.TextWrapping = TextWrapping.NoWrap;
                note.TextTrimming = TextTrimming.CharacterEllipsis;
                ToolTip.SetTip(note, description);
                details.Children.Add(note);
            }

            if (runtime is not null && output is not null)
            {
                AddHeaderLifecycle(
                    actions,
                    runtime,
                    CatalogActionSubject.Entry(entry.Id),
                    target.RunApplication ? "Start" : "Run",
                    target.Name ?? CatalogIds.Local(target.Id)
                );

                Grid.SetColumn(output.StatusBadge, 1);
                titleRow.Children.Add(output.StatusBadge);
                Grid.SetRow(output, 1);
                detailPage.Children.Add(output);
            }

            var editLabel = isLink ? "Edit link" : "Edit application";
            var edit = DesktopApp.Command(
                editLabel,
                () => EditAsync(CatalogActionSubject.Entry(entry.Id)),
                hint: () => isLink
                    ? $"Edit the shortcut to {target.Name ?? CatalogIds.Local(target.Id)}. You can change its target or where it appears in the catalog."
                    : $"Edit how {target.Name ?? CatalogIds.Local(target.Id)} starts and stops, which scripts it runs, and what output it watches."
            );
            InterfaceIcon.SetButtonLabel(edit, "Edit", editLabel);
            actions.Children.Add(edit);
            actions.Children.Add(
                MenuButton(
                    $"More actions for {target.Name ?? CatalogIds.Local(target.Id)}",
                    CreateCatalogMenu(
                        EntryMenuActions(entry, target),
                        isGridOverflow: false,
                        registerRefresh: activeLifecycleUpdates.Add
                    )
                )
            );
            foreach (var action in actions.Children)
            {
                action.VerticalAlignment = VerticalAlignment.Center;
            }
        }

        Grid DetailTitleRow(
            string name,
            string id,
            string displayId,
            string idLabel,
            string identityHint,
            string? parentGroupId,
            Control? openUrl)
        {
            var title = PageTitle(name);
            title.TextWrapping = TextWrapping.NoWrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(title, title.Text);
            title.VerticalAlignment = VerticalAlignment.Center;
            var heading = WithAppUrl(title, openUrl);
            if (parentGroupId is not null &&
                catalog?.Groups.FirstOrDefault(group => StringComparer.OrdinalIgnoreCase.Equals(group.Id, parentGroupId)) is
                    { } parent)
            {
                const string folderUpIcon = "FolderUp";
                var folderUp = new Button
                {
                    Content = InterfaceIcon.Create(folderUpIcon),
                    Classes = { "command" },
                    Padding = new Thickness(4),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Avalonia.Automation.AutomationProperties.SetName(folderUp, "Go to parent group");
                DesktopApp.SetCommandHint(folderUp, $"Go to parent group {parent.Name}.");
                folderUp.Click += (_, _) =>
                {
                    RevealGroup(parent.Id);
                    ShowGroup(parent);
                };
                DockPanel.SetDock(folderUp, Dock.Left);
                heading = new DockPanel { Children = { folderUp, heading } };
            }

            var titleRow = new Grid
            {
                ColumnDefinitions = new("*,Auto,Auto,Auto"),
                ColumnSpacing = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { heading }
            };
            var identity = DesktopApp.Text(displayId);
            identity.FontSize = 12;
            identity.MaxWidth = 160;
            identity.TextWrapping = TextWrapping.NoWrap;
            identity.TextTrimming = TextTrimming.CharacterEllipsis;
            identity.VerticalAlignment = VerticalAlignment.Center;
            DesktopApp.SetCommandHint(identity, identityHint);
            identity.Bind(
                SelectableTextBlock.ForegroundProperty,
                new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("YardMuted")
            );
            Grid.SetColumn(identity, 2);
            titleRow.Children.Add(identity);
            var copyId = ClipboardButton.Create($"Copy {idLabel}", $"Copy the full {idLabel} for use in automation.", () => id);
            Grid.SetColumn(copyId, 3);
            titleRow.Children.Add(copyId);
            return titleRow;
        }

        HyperlinkButton? AppUrlButton(Entry entry, Entry target)
        {
            if (CatalogActionService.ResolveOpenUrl(target) is not { } url)
            {
                return null;
            }

            var browser = CreateAppUrlButton();
            DesktopApp.SetCommandHint(browser, $"Open {url.AbsoluteUri} in your browser.");
            browser.Click += async (_, args) =>
            {
                // The tree and tile headings also handle clicks to navigate to details.
                args.Handled = true;
                await ExecuteCatalogActionAsync(CatalogActionSubject.Entry(entry.Id), CatalogActionId.OpenUrl);
            };
            return browser;
        }

        static void SetAppUrlVisibility(HyperlinkButton? browser, RunSnapshot? snapshot)
        {
            if (browser is not null)
            {
                browser.IsVisible = snapshot?.CanOpenUrl == true;
            }
        }

        WrapPanel GroupActions(Group? group)
        {
            var groupId = group?.Id;
            var actions = new WrapPanel { ItemSpacing = 7, LineSpacing = 7 };
            if (owner?.Runtime is { } runtime)
            {
                AddHeaderLifecycle(
                    actions,
                    runtime,
                    CatalogActionSubject.Folder(groupId),
                    "Start",
                    group?.Name ?? rootName,
                    separateFollowing: true
                );
            }

            CatalogActionGroup? previousGroup = null;
            foreach (var action in GroupMenuActions(group).Where(static action => action.Group != CatalogActionGroup.Lifecycle))
            {
                if (previousGroup.HasValue && previousGroup.Value != action.Group)
                {
                    actions.Children.Add(CreateActionDivider());
                }

                previousGroup = action.Group;
                AddCatalogButton(action);
            }

            if (group is null && store is not null)
            {
                foreach (var failed in store.GroupFiles.Where(static file => file.Error is not null))
                {
                    actions.Children.Add(DesktopApp.Text($"{failed.Path}: {failed.Error}"));
                    actions.Children.Add(
                        GroupFileCommand(
                            "Reload",
                            "Refresh",
                            () => ChangeLinkedGroupAsync(failed, CatalogActionId.ReloadGroupFile),
                            "Try loading the group file again after fixing the error."
                        )
                    );
                    actions.Children.Add(
                        GroupFileCommand(
                            "Unlink",
                            "Link",
                            () => ChangeLinkedGroupAsync(failed, CatalogActionId.UnlinkGroupFile),
                            "Remove the failed reference from the catalog and keep the file on disk."
                        )
                    );
                }
            }

            return actions;

            void AddCatalogButton(CatalogAction action)
            {
                var button = new Button
                {
                    IsEnabled = store is not null && (action.Unavailable?.Invoke() is null), Classes = { "command" }
                };
                button.Classes.Set("accent", action.Id == CatalogActionId.CreateApplication);
                button.Classes.Set("danger", action.Danger);
                InterfaceIcon.SetButtonLabel(
                    button,
                    CatalogActionIcon(action.Id),
                    action.Label,
                    onAccent: action.Id == CatalogActionId.CreateApplication
                );
                DesktopApp.SetCommandHint(
                    button,
                    button.IsEnabled ? action.Hint ?? $"{action.Label} in {group?.Name ?? rootName}." :
                    store is null ? "The catalog is unavailable." : "Create an app in this catalog file first."
                );

                actions.Children.Add(button);
                button.Click += async (_, _) =>
                {
                    if (action.Unavailable?.Invoke() is null)
                    {
                        await action.Execute();
                    }
                };
            }
        }

        Task EditAsync(CatalogActionSubject subject)
            => store is null
                ? Task.CompletedTask
                : CatalogActionService.EditAsync(
                    store,
                    subject,
                    group => EditGroupAsync(group, group.Id),
                    app => EditApplicationAsync(app, app.Id),
                    link => EditLinkAsync(link, link.Id)
                );

        Task CreateAsync(CatalogActionId action, string? groupId)
            => store is null
                ? Task.CompletedTask
                : CatalogActionService.CreateAsync(
                    store,
                    action,
                    groupId,
                    group => EditGroupAsync(group, null),
                    app => EditApplicationAsync(app, null),
                    link => EditLinkAsync(link, null)
                );

        async Task ChangeCatalogAsync(Func<Task> change)
        {
            try
            {
                await change();
            }
            catch (GroupFileChangedException changed)
            {
                await OfferReloadAsync(changed);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException
                                                  or UnauthorizedAccessException or CatalogValidationException
                                                  or KeyNotFoundException or InvalidDataException
                                                  or System.Text.Json.JsonException)
            {
                LogCatalogRejection(exception);
                await this.Navigation.Shell.ShowPromptAsync(
                    "Catalog change failed",
                    DesktopApp.Text(exception.Message),
                    "Close",
                    showCancel: false,
                    actionHint: "Close the error and return to the catalog."
                );
            }
        }

        async Task EditGroupAsync(Group group, string? originalId)
        {
            var ownerId = originalId ?? group.GroupBehavior?.GroupId;
            if (store is null || !await CheckGroupSourceAsync(ownerId))
            {
                return;
            }

            var document = store.GetDocumentCatalog(ownerId);
            var source = store.GetGroupFile(ownerId);
            var dialog = new PlacementDefinitionPage(
                document,
                group,
                async (updated, groupNamespace) =>
                {
                    if (source is not null && source.RootId == originalId && owner?.Runtime is { } runtime)
                    {
                        return await SaveDefinitionAsync(() => runtime.SaveLinkedRootAsync(
                                source.RegistrationId,
                                updated,
                                groupNamespace ?? "",
                                document
                            )
                        );
                    }

                    return await SaveDefinitionAsync(() => store.CommitAsync(
                            ownerId,
                            current => CatalogEdits.SaveGroup(current, updated, originalId),
                            expectedSource: document
                        )
                    );
                },
                source
            );
            this.Navigation.ShowPage(dialog);
        }

        async Task EditApplicationAsync(Entry entry, string? originalId)
        {
            var ownerId = originalId ?? entry.GroupBehavior?.GroupId;
            if (store is null || !await CheckGroupSourceAsync(ownerId))
            {
                return;
            }

            var document = store.GetDocumentCatalog(ownerId);
            var dialog = new ApplicationDefinitionPage(
                document,
                entry,
                originalId,
                async updated =>
                {
                    return await SaveDefinitionAsync(() => store.CommitAsync(
                            ownerId,
                            current => CatalogEdits.SaveEntry(current, updated, originalId),
                            expectedSource: document
                        )
                    );
                },
                store.GetGroupFile(ownerId) is null ? null : CatalogStore.ConfigDirectoryToken,
                store.GetGroupFile(ownerId)?.Namespace
            );
            this.Navigation.ShowPage(dialog);
        }

        async Task EditLinkAsync(Entry link, string? originalId)
        {
            var ownerId = originalId ?? link.GroupBehavior?.GroupId;
            if (store is null || !await CheckGroupSourceAsync(ownerId))
            {
                return;
            }

            var document = store.GetDocumentCatalog(ownerId);
            var dialog = new PlacementDefinitionPage(
                document,
                link,
                async updated =>
                {
                    return await SaveDefinitionAsync(() => store.CommitAsync(
                            ownerId,
                            current => CatalogEdits.SaveEntry(current, updated, originalId),
                            expectedSource: document
                        )
                    );
                },
                store.GetGroupFile(ownerId)?.Namespace
            );
            this.Navigation.ShowPage(dialog);
        }

        string GroupIcon(Group group)
            => store?.GetGroupFile(group.Id)?.RootId == group.Id ? "LinkedFolder" : "Folder";

        async Task ChooseDestinationAsync(string entryId, CatalogActionId action)
        {
            var move = action == CatalogActionId.MoveToGroup;
            if (store is null || (move && !await CheckGroupSourceAsync(entryId)))
            {
                return;
            }

            await ChangeCatalogAsync(() => CatalogActionService.ExecuteDestinationAsync(
                    store,
                    entryId,
                    action,
                    rootName,
                    ChooseAsync,
                    CancellationToken.None
                )
            );

            async Task<int?> ChooseAsync(IReadOnlyList<(string? Id, string Label)> destinations)
            {
                var choice = new ComboBox
                {
                    ItemsSource = destinations.Select(static destination => destination.Label).ToArray(),
                    SelectedIndex = move ? -1 : 0
                };
                var hint = move
                    ? "Choose where to move this item. The destination must be in the same catalog file."
                    : "Choose the group where the new copy will appear.";
                var body = new StackPanel
                {
                    Spacing = 8, Children = { new FieldLabel(choice, "Destination group", hint), choice }
                };
                var confirmed = await this.Navigation.Shell.ShowPromptAsync(
                    move ? "Move to group" : "Copy to group",
                    body,
                    move ? "Move" : "Copy",
                    () => choice.SelectedIndex >= 0,
                    actionHint: move ? "Move this item to the selected group." : "Create a separate copy in the selected group."
                );
                return confirmed ? choice.SelectedIndex : null;
            }
        }

        async Task<string?> SaveDefinitionAsync(Func<Task> save)
        {
            try
            {
                await save();
                return null;
            }
            catch (GroupFileChangedException changed)
            {
                await OfferReloadAsync(changed);
                return changed.Message;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                                  or CatalogValidationException or KeyNotFoundException or InvalidDataException
                                                  or System.Text.Json.JsonException)
            {
                LogCatalogRejection(exception);
                throw;
            }
        }

        void LogCatalogRejection(Exception exception)
        {
            // CatalogDocumentStore records document write I/O failures at the storage boundary.
            if (exception is not (IOException or UnauthorizedAccessException))
            {
                logging?.Factory.CreateLogger<DesktopApp>()
                    .LogWarning(
                        "Catalog change rejected ({ErrorType}, {ErrorCode})",
                        exception.GetType().Name,
                        exception.HResult
                    );
            }
        }

        async Task<bool> CheckGroupSourceAsync(string? id)
        {
            try
            {
                store?.CheckSource(id);
                return true;
            }
            catch (GroupFileChangedException changed)
            {
                await OfferReloadAsync(changed);
                return false;
            }
        }

        async Task OfferReloadAsync(GroupFileChangedException changed)
        {
            logging?.Factory.CreateLogger<DesktopApp>()
                .LogWarning("Catalog operation interrupted because the linked file changed");
            if (owner?.Runtime is { } runtime && await this.Navigation.Shell.ShowPromptAsync(
                    "Group file changed",
                    DesktopApp.Text(changed.Message),
                    "Stop apps and reload",
                    actionHint: "Stop affected apps and load the latest group definitions from disk."
                ))
            {
                await ChangeCatalogAsync(() => runtime.ReloadGroupFileAsync(changed.RegistrationId));
            }
        }

        async Task ChangeLinkedGroupAsync(LinkedGroupFile source, CatalogActionId action)
        {
            var reload = action == CatalogActionId.ReloadGroupFile;
            if (store is null || owner?.Runtime is not { } runtime)
            {
                return;
            }

            var service = new CatalogActionService(runtime);
            await ChangeCatalogAsync(() => service.ChangeGroupFileAsync(
                    store,
                    source.RegistrationId,
                    action,
                    path => this.Navigation.Shell.ShowPromptAsync(
                        reload ? "Reload linked group" : "Unlink group",
                        DesktopApp.Text(path),
                        reload ? "Stop apps and reload" : "Stop apps and unlink",
                        actionHint: reload
                            ? $"Stop affected apps and load the latest definitions from {path}."
                            : $"Stop affected apps and remove {path} from the catalog. The file stays on disk."
                    ),
                    CancellationToken.None
                )
            );
        }

        async Task RegisterGroupFileAsync(CatalogActionId action)
        {
            var create = action == CatalogActionId.CreateGroupFile;
            const string suggestedFileName = "process-yard.json";
            var title = create ? "Create group in file" : "Link existing group file";
            var path = new TextBox { PlaceholderText = create ? suggestedFileName : "Absolute file path" };
            var name = new TextBox();
            var groupNamespace = new TextBox();
            var status = new TextBlock();
            var body = new StackPanel { Spacing = 8 };
            if (create)
            {
                body.Children.Add(
                    new FieldLabel(name, "Group name", "The name shown for this group in the catalog.", required: true)
                );
                body.Children.Add(name);
                body.Children.Add(
                    new FieldLabel(
                        groupNamespace,
                        "Namespace",
                        "Prefix IDs from this file so they can coexist with the same local IDs in other files.",
                        required: false
                    )
                );
                body.Children.Add(groupNamespace);
            }

            var browse = GroupFileCommand(
                "Browse",
                "GroupFileBrowse",
                BrowseAsync,
                create ? "Choose a location and filename for the new group." : "Locate an existing group JSON file."
            );
            var pathRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { path, browse } };
            Grid.SetColumn(browse, 1);
            body.Children.Add(
                new FieldLabel(
                    path,
                    "Group file path",
                    create
                        ? "The absolute path where the new group file will be saved."
                        : "The absolute path to an existing group JSON file.",
                    required: true
                )
            );
            body.Children.Add(pathRow);
            body.Children.Add(status);
            if (await this.Navigation.Shell.ShowPromptAsync(
                    title,
                    body,
                    create ? "Create" : "Link",
                    () =>
                    {
                        if (path.Text is not { } value || !Path.IsPathFullyQualified(value) || (create &&
                                (string.IsNullOrWhiteSpace(name.Text) || (!string.IsNullOrWhiteSpace(groupNamespace.Text) &&
                                                                          !CatalogValidation.IsValidId(
                                                                              groupNamespace.Text.Trim()
                                                                          )))))
                        {
                            status.Text = create
                                ? "Enter an absolute path and group name. If supplied, use letters, digits, dots, underscores, or hyphens in the namespace."
                                : "Enter the absolute path to an existing group file.";
                            return false;
                        }

                        return true;
                    },
                    actionHint: create
                        ? "Write the new group definition and register the file in this catalog."
                        : "Register the existing group file and save future edits back to it."
                ))
            {
                if (create && File.Exists(path.Text!))
                {
                    if (await this.Navigation.Shell.ShowPromptAsync(
                            "Group file already exists",
                            DesktopApp.Text(path.Text!),
                            "Link existing file",
                            actionHint: $"Link the file that already exists at {path.Text} and leave its contents intact."
                        ))
                    {
                        await ChangeCatalogAsync(() => store!.AddGroupFileAsync(path.Text!, permanent: true));
                    }
                }
                else
                {
                    await ChangeCatalogAsync(() => create
                        ? store!.CreateGroupFileAsync(path.Text!, name.Text!.Trim(), groupNamespace.Text?.Trim())
                        : store!.AddGroupFileAsync(path.Text!, permanent: true)
                    );
                }
            }

            async Task BrowseAsync()
            {
                try
                {
                    var storage = window.StorageProvider;
                    using var selected = create
                        ? await storage.SaveFilePickerAsync(
                            new FilePickerSaveOptions
                            {
                                Title = title, SuggestedFileName = suggestedFileName, ShowOverwritePrompt = false
                            }
                        )
                        : (await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title })).FirstOrDefault();
                    if (selected?.TryGetLocalPath() is { } selectedPath)
                    {
                        path.Text = selectedPath;
                        status.Text = null;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logging?.Factory.CreateLogger<DesktopApp>()
                        .LogError(
                            "Catalog file selection failed ({ErrorType}, {ErrorCode})",
                            error.GetType().Name,
                            error.HResult
                        );
                    status.Text = error.Message;
                }
            }
        }

        static Button GroupFileCommand(string label, string icon, Func<Task> execute, string hint)
        {
            var button = DesktopApp.Command(label, execute, hint: () => hint);
            InterfaceIcon.SetButtonLabel(button, icon, label);
            return button;
        }
    }

    private static Action<string> StatusGlyphUpdater(ContentControl icon, TextBlock label)
    {
        string? previousKey = null;
        IDisposable? binding = null;
        return key =>
        {
            if (previousKey != key)
            {
                binding?.Dispose();
                binding = InterfaceIcon.SetIcon(icon, key);
                previousKey = key;
            }

            icon.Classes.Set("running", label.Classes.Contains("running"));
            icon.Classes.Set("waiting", label.Classes.Contains("waiting"));
            icon.Classes.Set("transition", label.Classes.Contains("transition"));
            icon.Classes.Set("failed", label.Classes.Contains("failed"));
        };
    }

    private static string StatusHint(TextBlock label, RunSnapshot? snapshot, bool runApplication)
    {
        if (!runApplication && RunSnapshot.GetScriptStatus(snapshot) == ScriptRunResult.Failed)
        {
            var detail = snapshot?.StatusHint ?? snapshot?.Failure;
            return detail ?? (snapshot?.ExitCode is { } exitCode ? $"Exited with code {exitCode}." : label.Text ?? "Failed");
        }

        return snapshot?.StatusHint ?? label.Text ?? "Stopped";
    }

    private static string ShowStatus(TextBlock label, RunSnapshot? snapshot, bool runApplication, RuntimeManager? runtime)
    {
        var state = snapshot?.State ?? ProcessState.Stopped;
        var text = snapshot?.Activity ?? RuntimeStatusLabels.GetLabel(state);
        var (style, glyph) = state switch
        {
            ProcessState.Stopped => ("stopped", "Stop"),
            ProcessState.Running => ("running", "StatusDot"),
            ProcessState.Completed => ("running", "Check"),
            ProcessState.WaitingAfterSuccess => ("waiting", "Pause"),
            ProcessState.Preparing or ProcessState.CleaningUp or ProcessState.WaitingForLock
                or ProcessState.AwaitingStartupKeyword or ProcessState.Processing
                or ProcessState.Stopping => ("transition", "Refresh"),
            ProcessState.Failed or ProcessState.PreparationTimedOut or ProcessState.WaitingAfterFailure
                or ProcessState.StartupTimedOut => ("failed", "Failure")
        };
        if (!runApplication && RunSnapshot.GetScriptStatus(snapshot) is { } scriptStatus)
        {
            var (scriptStyle, scriptGlyph) = scriptStatus switch
            {
                ScriptRunResult.NotRun => ("secondary", "NotRun"),
                ScriptRunResult.Succeeded => ("running", "Check"),
                ScriptRunResult.Failed => ("failed", "Failure"),
                ScriptRunResult.Cancelled => ("secondary", "Cancel")
            };
            text = (scriptStatus == ScriptRunResult.Failed ? snapshot?.Activity : null) ??
                   RuntimeStatusLabels.GetLabel(scriptStatus);
            (style, glyph) = (scriptStyle, scriptGlyph);
        }

        label.Text = RuntimeStatusLabels.ElapsedText(runtime, snapshot, runApplication) is { } elapsed
            ? $"{text} В· {elapsed}"
            : text;
        label.Classes.Set("running", style == "running");
        label.Classes.Set("waiting", style == "waiting");
        label.Classes.Set("transition", style == "transition");
        label.Classes.Set("failed", style == "failed");
        return glyph;
    }

    private static TextBlock PageTitle(string title) => new()
    {
        Text = title, Classes = { "page-title" }, TextWrapping = TextWrapping.Wrap
    };

    internal static HyperlinkButton CreateAppUrlButton()
    {
        var button = new HyperlinkButton
        {
            Content = TreeActionIcon(InterfaceIcon.Create(CatalogActionIcon(CatalogActionId.OpenUrl))),
            Padding = new Thickness(TreeActionPadding),
            VerticalAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(button, "Open URL");
        return button;
    }

    internal static Control WithAppUrl(Control name, Control? openUrl)
    {
        if (openUrl is null)
        {
            return name;
        }

        // Keep the button next to short names and reserve its width when the name needs trimming.
        var heading = new Grid
        {
            ColumnDefinitions = new("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left, Children = { name, openUrl }
        };
        Grid.SetColumn(openUrl, 1);
        return heading;
    }

    private static OverviewItem CreateOverviewItem(
        Button navigation,
        Control title,
        Control status,
        Control prefix,
        string menuLabel,
        IReadOnlyList<CatalogAction> actions,
        Control? commands = null,
        Control? gridBrowser = null,
        Control? tileBrowser = null,
        Action<Action>? registerRefresh = null)
    {
        prefix.MinWidth = StartupPrefixMinWidth;
        var menu = MenuButton(
            menuLabel,
            CreateCatalogMenu(actions, isGridOverflow: false, registerRefresh: registerRefresh),
            compact: true
        );
        menu.HorizontalAlignment = HorizontalAlignment.Right;

        var contextMenu = CreateCatalogMenu(actions, isGridOverflow: false, registerRefresh: registerRefresh);
        contextMenu.Placement = PlacementMode.Pointer;
        contextMenu.PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipX |
                                                    PopupPositionerConstraintAdjustment.FlipY |
                                                    PopupPositionerConstraintAdjustment.SlideX |
                                                    PopupPositionerConstraintAdjustment.SlideY;
        var gridActions = new List<Control>();
        var overflow = new List<CatalogAction>();
        var inlineActions = new List<(CatalogActionGroup Group, Button Button, Border? Divider)>();
        CatalogActionGroup? inlineGroup = null;
        var lifecycleUpdates = new List<(CatalogAction Action, Action<LifecycleAction> Update)>();
        foreach (var action in actions)
        {
            var group = action.Group;
            var placement = CatalogActionService.GridPlacementFor(action.Id);
            if (placement is GridActionPlacement.Hidden or GridActionPlacement.AfterName)
            {
                continue;
            }

            if (placement == GridActionPlacement.Overflow)
            {
                overflow.Add(action);
                continue;
            }

            Border? divider = null;
            if (inlineGroup is { } previousInlineGroup && previousInlineGroup != group)
            {
                divider = CreateActionDivider();
                gridActions.Add(divider);
            }

            var button = Command(
                action.Label,
                () => action.Unavailable?.Invoke() is null ? action.Execute() : Task.CompletedTask,
                action.Unavailable,
                () => action.Lifecycle is { } lifecycle && action.ReadAvailability is { } read &&
                      action.LifecycleHint is { } lifecycleHint
                    ? lifecycleHint(lifecycle with { Count = CatalogActionService.CountFor(read(), action.Id) })
                    : action.Hint ?? action.Label
            );
            var glyph = InterfaceIcon.Create(CatalogActionIcon(action.Id));
            var icon = TreeActionIcon(glyph);
            if (action.Lifecycle is { } lifecycle)
            {
                var (_, brush) = LifecycleResources(lifecycle.Appearance);
                glyph.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension(brush));
                var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { icon, count } };
                lifecycleUpdates.Add((action, UpdateLifecycle));

                void UpdateLifecycle(LifecycleAction state)
                {
                    button.IsVisible = state.Count > 0;
                    count.Text = state.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Avalonia.Automation.AutomationProperties.SetName(button, state.CountLabel);
                }
            }
            else
            {
                button.Content = icon;
            }

            button.Padding = new Thickness(TreeActionPadding);
            button.Classes.Add("compact-menu");
            button.Classes.Set("danger", action.Danger);
            if (action.Lifecycle is null)
            {
                Avalonia.Automation.AutomationProperties.SetName(button, action.Label);
            }

            gridActions.Add(button);
            inlineActions.Add((group, button, divider));
            inlineGroup = group;
        }

        RefreshActions();
        registerRefresh?.Invoke(RefreshActions);

        void RefreshActions()
        {
            if (lifecycleUpdates.Count > 0)
            {
                var availability = lifecycleUpdates[0].Action.ReadAvailability!();
                foreach (var (action, update) in lifecycleUpdates)
                {
                    update(action.Lifecycle!.Value with { Count = CatalogActionService.CountFor(availability, action.Id) });
                }
            }

            RefreshDividers();
        }

        void RefreshDividers()
        {
            CatalogActionGroup? previousVisibleGroup = null;
            Border? pending = null;
            foreach (var (actionGroup, button, separator) in inlineActions)
            {
                if (separator is not null)
                {
                    separator.IsVisible = false;
                    pending = separator;
                }

                if (button.IsVisible)
                {
                    if (pending is not null)
                    {
                        pending.IsVisible = previousVisibleGroup.HasValue && previousVisibleGroup.Value != actionGroup;
                        pending = null;
                    }

                    previousVisibleGroup = actionGroup;
                }
            }
        }

        if (overflow.Count > 0)
        {
            gridActions.Add(MenuButton(menuLabel, CreateCatalogMenu(overflow, isGridOverflow: true), compact: true));
        }

        return new OverviewItem(
            navigation,
            title,
            status,
            prefix,
            menu,
            contextMenu,
            commands,
            gridActions,
            gridBrowser,
            tileBrowser
        );
    }

    private static Border CreateActionDivider() => new() { Classes = { "overview-action-divider" } };

    private static Viewbox TreeActionIcon(Control icon)
        => new() { Width = TreeActionIconSize, Height = TreeActionIconSize, Child = icon };

    private static Button MenuButton(string label, ContextMenu menu, bool compact = false)
    {
        var icon = InterfaceIcon.Create(compact ? "CompactMore" : "More");
        var button = new Button { Content = compact ? TreeActionIcon(icon) : icon, ContextMenu = menu, Classes = { "command" } };
        if (compact)
        {
            button.Classes.Add("compact-menu");
            button.Padding = new Thickness(TreeActionPadding);
        }

        Avalonia.Automation.AutomationProperties.SetName(button, label);
        DesktopApp.SetCommandHint(
            button,
            $"Show additional commands for {label["More actions for ".Length..]}, such as editing or managing the catalog entry."
        );
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        button.Click += (_, _) => menu.Open(button);
        return button;
    }

    private static ContextMenu CreateCatalogMenu(
        IEnumerable<CatalogAction> actions,
        bool isGridOverflow,
        Action<Action>? registerRefresh = null)
    {
        var menu = new ContextMenu();
        var lifecycleItems = new List<(MenuItem Item, CatalogAction Action, CountedLabel Label)>();
        CatalogActionGroup? previousGroup = null;
        foreach (var action in actions.Where(action => CatalogActionService.IsVisibleInMenu(action.Id, isGridOverflow)))
        {
            if (previousGroup.HasValue && previousGroup.Value != action.Group)
            {
                menu.Items.Add(new Separator());
            }

            var item = CreateMenuAction(action);
            menu.Items.Add(item);
            if (action.Lifecycle is { } state)
            {
                var label = new CountedLabel(state.Label, state.Count);
                item.Header = label;
                lifecycleItems.Add((item, action, label));
            }

            previousGroup = action.Group;
        }

        menu.Opened += (_, _) => Refresh();
        if (lifecycleItems.Count > 0)
        {
            registerRefresh?.Invoke(() =>
                {
                    if (menu.IsOpen)
                    {
                        Refresh();
                    }
                }
            );
        }

        return menu;

        void Refresh()
        {
            var availability = lifecycleItems.Count > 0 ? lifecycleItems[0].Action.ReadAvailability!() : default;
            foreach (var (item, action, label) in lifecycleItems)
            {
                var state = action.Lifecycle!.Value with { Count = CatalogActionService.CountFor(availability, action.Id) };
                label.SetCount(state.Count);
                if (action.LifecycleHint is { } lifecycleHint)
                {
                    ToolTip.SetTip(item, lifecycleHint(state));
                }

                Avalonia.Automation.AutomationProperties.SetName(item, state.CountLabel);
                item.IsVisible = state.Count > 0;
            }

            Separator? pending = null;
            var hasVisibleItem = false;
            foreach (var item in menu.Items)
            {
                if (item is Separator separator)
                {
                    separator.IsVisible = false;
                    pending = separator;
                }
                else if (item is MenuItem { IsVisible: true })
                {
                    if (pending is not null)
                    {
                        pending.IsVisible = hasVisibleItem;
                        pending = null;
                    }

                    hasVisibleItem = true;
                }
            }
        }
    }

    private static (string Icon, string Brush) LifecycleResources(LifecycleAppearance appearance)
        => appearance switch
        {
            LifecycleAppearance.Start => ("Play", "YardPositive"),
            LifecycleAppearance.Restart => ("Refresh", "YardRestart"),
            LifecycleAppearance.Stop => (InterfaceIcon.StopAction, "YardDanger")
        };

    private static string CatalogActionIcon(CatalogActionId action)
        => action switch
        {
            CatalogActionId.Start => "Play",
            CatalogActionId.Stop => InterfaceIcon.StopAction,
            CatalogActionId.Restart or CatalogActionId.ReloadGroupFile => "Refresh",
            CatalogActionId.CreateApplication => "MonitorAdd",
            CatalogActionId.CreateGroup => "Add",
            CatalogActionId.AddLink or CatalogActionId.CreateLink or CatalogActionId.UnlinkGroupFile => "Link",
            CatalogActionId.CreateGroupFile => "GroupFileAdd",
            CatalogActionId.LinkGroupFile => "GroupFileLink",
            CatalogActionId.Edit => "Edit",
            CatalogActionId.Delete => "Trash",
            CatalogActionId.Copy or CatalogActionId.CopyToGroup => "Copy",
            CatalogActionId.MoveToGroup => "Folder",
            CatalogActionId.OpenUrl => "OpenExternal"
        };

    private static MenuItem CreateMenuAction(CatalogAction action)
    {
        var item = new MenuItem { Header = action.Label, Icon = InterfaceIcon.Create(CatalogActionIcon(action.Id)) };
        item.Classes.Set("danger", action.Danger);
        if (action.Lifecycle is { } lifecycle)
        {
            if (item.Icon is Control glyph)
            {
                var (_, brush) = LifecycleResources(lifecycle.Appearance);
                glyph.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension(brush));
            }
        }

        if (action.Hint is { } hint)
        {
            ToolTip.SetTip(item, hint);
        }

        if (action.Unavailable is { } unavailable)
        {
            item.AttachedToVisualTree += (_, _) =>
            {
                var reason = unavailable();
                item.IsEnabled = reason is null;
                ToolTip.SetShowOnDisabled(item, true);
                ToolTip.SetTip(item, reason ?? action.Hint);
            };
        }

        item.Click += async (_, _) =>
        {
            if (action.Unavailable?.Invoke() is null)
            {
                await action.Execute();
            }
        };
        return item;
    }

    private static Avalonia.Media.Imaging.WriteableBitmap? LoadIcon(string? executable)
    {
        if (ExecutableIcon.ReadPixels(executable) is not { } pixels)
        {
            return null;
        }

        const int size = ExecutableIcon.SizePixels;
        const int rowBytes = size * 4;
        var bitmap = new Avalonia.Media.Imaging.WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888,
            Avalonia.Platform.AlphaFormat.Premul
        );
        using var frame = bitmap.Lock();
        for (var row = 0; row < size; row++)
        {
            System.Runtime.InteropServices.Marshal.Copy(pixels, row * rowBytes, frame.Address + row * frame.RowBytes, rowBytes);
        }

        return bitmap;
    }
}