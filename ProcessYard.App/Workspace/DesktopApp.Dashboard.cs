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
        const double splitterWidth = 5;
        const int elapsedRefreshIntervalSeconds = 1;
        var catalog = store?.Current;
        var dashboard = new Grid { ColumnDefinitions = new("294,Auto,*") };
        var navigation = new StackPanel { Spacing = 1 };
        var details = new StackPanel { Spacing = 8 };
        var detailPage = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 8, Margin = new Thickness(22, 14) };
        detailPage.Children.Add(details);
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
            workspaceContent.Width = Math.Max(minimumWorkspaceWidth, viewportWidth);
        };
        var choices = new Dictionary<object, Control>();
        var expanders = new Dictionary<object, Panel>();
        var rootKey = new object();
        var groupCounts = catalog is not null && applications is not null
            ? GroupCounters.Build(catalog, [])
            : System.Collections.Immutable.ImmutableDictionary<string, GroupCounters>.Empty;
        var visibleCounts = new Dictionary<string, GroupCounterIndicators>(StringComparer.OrdinalIgnoreCase);
        var activeCardUpdates = new Dictionary<string, Action<RunSnapshot?>>(StringComparer.OrdinalIgnoreCase);
        var visibleStatuses = new Dictionary<string, Action<RunSnapshot?>>(StringComparer.OrdinalIgnoreCase);
        var catalogColumn = dashboard.ColumnDefinitions[0];
        catalogColumn.Width = new GridLength(this._preferences.NavigationWidth);
        catalogColumn.MinWidth = DesktopLayoutLimits.MinNavigationWidth;
        catalogColumn.MaxWidth = DesktopLayoutLimits.MaxNavigationWidth;
        var sidebar = new DockPanel();
        var title = new TextBlock { Text = "Applications", Classes = { "section-title" }, Margin = new Thickness(16, 18, 12, 8) };
        DockPanel.SetDock(title, Dock.Top);
        sidebar.Children.Add(title);
        sidebar.Children.Add(new ScrollViewer
        {
            Name = "CatalogTreeScroll",
            Content = navigation,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        });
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
        const string createApplicationLabel = "Create application";
        const string createGroupLabel = "Create group";
        const string addLinkLabel = "Add link";
        const string createGroupFileLabel = "Create group in file…";
        const string linkGroupFileLabel = "Link existing group file…";
        const string createGroupFileHint = "Create a JSON file for a new top-level group and register it in this catalog.";
        const string linkGroupFileHint = "Register an existing group JSON file so edits are saved back to that file.";
        const string reloadGroupFileHint = "Stop this group's apps and load the latest definitions from disk.";
        const string deleteGroupLabel = "Delete group";
        var rootHeader = CatalogChoice(
            CatalogRowLabel(InterfaceIcon.Create("Element4"), rootName, rootSummary),
            () => ShowGroup(null),
            rootName
        );
        var dragDrop = store is null
            ? null
            : new CatalogDragDrop(
                store,
                (group, source, destination, position) => ChangeCatalogAsync(() =>
                    group && store.CanReorderGroupFile(source, destination, position)
                        ? store.ReorderGroupFileAsync(source, destination, position)
                        : store.CommitAsync(
                            source,
                            document => CatalogEdits.MoveRelative(document, group, source, destination, position)
                        )
                )
            );
        var refreshFolderActions = new List<Action>();
        var rootRow = CatalogRow(
            rootKey, rootHeader, 0, name: rootName, menu: store is null ? null : GroupMenu(null),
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
            DesktopApp.SetCommandHint(rootHeader, "The application catalog is unavailable.");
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
                        RefreshCounters();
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
                    update(state);
                    if (state is not null && RuntimeStatusLabels.HasLiveElapsedTime(state, runApplication))
                    {
                        liveStatuses[id] = state;
                    }
                    else
                    {
                        liveStatuses.Remove(id);
                    }
                    if (activeCardUpdates.TryGetValue(id, out var updateCard))
                    {
                        updateCard(state);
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

        if (selection is { } currentSelection)
        {
            var selected = entries.FirstOrDefault(row => Equals(
                    ManagedApplications.SelectionKey(row.Occurrence),
                    currentSelection.Key
                )
            );
            var group = catalog.Groups.FirstOrDefault(item => Equals(ManagedApplications.SelectionKey(item), currentSelection.Key)
            );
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
                if (ReferenceEquals(this._dashboard, dashboard) && !ReferenceEquals(catalog, store!.Current))
                {
                    var expanded = expanders.Where(static pair => pair.Value.IsVisible)
                        .Select(static pair => pair.Key)
                        .ToHashSet();
                    this.SetDashboard(this.BuildDashboard(window, store, applications, selection, expanded));
                }
            }
        );

        IEnumerable<Group> Groups(string? groupId) => catalog!.Groups.Where(group
            => StringComparer.OrdinalIgnoreCase.Equals(group.GroupBehavior?.GroupId, groupId)
        );

        IEnumerable<ManagedApplicationRow> Entries(string? groupId) => entries.Where(row
            => StringComparer.OrdinalIgnoreCase.Equals(row.Occurrence.GroupBehavior?.GroupId, groupId)
        );

        string GroupTitle(Group group) => $"{group.Name} ({groupCounts[group.Id].Rows})";

        ((Group Group, Control Prefix)[] Groups, (ManagedApplicationRow Row, Control Prefix)[] Apps)
            ChildrenWithPrefixes(string? groupId)
        {
            var sequence = 0;
            // Folder startup visits groups before entries.
            var groups = Groups(groupId)
                .Select(group => (group, StartupPrefix(group.GroupBehavior, ref sequence))).ToArray();
            var apps = Entries(groupId)
                .Select(row => (row, StartupPrefix(row.Occurrence.GroupBehavior, ref sequence))).ToArray();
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
                var choice = CatalogChoice(
                    CatalogRowLabel(AppIcon(entry, target), name, statusLine), () => ShowDetails(entry, target), name
                );
                var updateGlyph = StatusGlyphUpdater(statusGlyph, status);
                var lifecycle = owner?.Runtime is { } runtime
                    ? LifecycleActions(
                        name, target.RunApplication ? "Start" : "Run",
                        () => EntryActions(runtime.Get(entry.Id)),
                        () => runtime.StartAsync(entry.Id), () => runtime.StopAsync(entry.Id), () => runtime.RestartAsync(entry.Id)
                    )
                    : default;
                rowUpdates.Add(
                    entry.Id,
                    (target.RunApplication, snapshot =>
                    {
                        updateGlyph(ShowStatus(status, snapshot, target.RunApplication, owner?.Runtime));
                        lifecycle.Update?.Invoke(EntryActions(snapshot));
                        var state = RuntimeStatusLabels.GetLabel(snapshot?.State ?? ProcessState.Stopped);
                        var description = target.RunApplication && state != status.Text
                            ? $"{name}, {state}, {status.Text}"
                            : $"{name}, {status.Text}";
                        if (Avalonia.Automation.AutomationProperties.GetName(choice) != description)
                        {
                            Avalonia.Automation.AutomationProperties.SetName(choice, description);
                        }

                        var statusHint
                            = $"Current runtime status for {name}. {StatusHint(status, snapshot, target.RunApplication)}";
                        DesktopApp.SetCommandHint(statusLine, statusHint);
                        DesktopApp.SetCommandHint(choice, $"Show details for {name}. {statusHint}");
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
                        EntryMenu(entry, target, true),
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
                    title
                );
                DesktopApp.SetCommandHint(
                    choice,
                    $"Show details for {group.Name}. Activate the selected group again to expand it."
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
                    DesktopApp.SetCommandHint(disclosure, $"{action} the entries in {group.Name}.");
                }
            }
        }

        static Control StartupPrefix(Placement? placement, ref int sequence)
        {
            if (placement?.IncludeInFolderActions == false)
            {
                return PrefixIcon(
                    "ExcludedPlacement", "Excluded from folder actions",
                    "Folder actions skip this item."
                );
            }

            if (placement?.AllowParallelStart == true)
            {
                return PrefixIcon(
                    "ParallelPlacement", "Parallel startup",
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
            return WithHint(label, $"Sequential startup position {number} in this folder.");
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
                ColumnDefinitions = new("26,Auto,*,Auto,Auto,Auto"),
                Margin = new Thickness(4 + depth * indentWidth, 0, 4, 0)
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

        Control? FolderActions(string? id, string name)
        {
            if (owner?.Runtime is not { } runtime)
            {
                return null;
            }

            var actions = LifecycleActions(
                name, "Start", ReadAvailability,
                () => runtime.StartFolderAsync(id), () => runtime.StopFolderAsync(id), () => runtime.RestartActiveAsync(id)
            );
            refreshFolderActions.Add(() => actions.Update(ReadAvailability()));
            return actions.Panel;

            (int Start, int Stop, int Restart) ReadAvailability() => runtime.GetFolderActionAvailability(id);
        }

        static (int Start, int Stop, int Restart) EntryActions(RunSnapshot? snapshot)
            => snapshot is null ? default : (
                snapshot.CanStart ? 1 : 0, snapshot.CanStop ? 1 : 0, snapshot.CanStop && snapshot.CanRestart ? 1 : 0
            );

        static (StackPanel Panel, Action<(int Start, int Stop, int Restart)> Update) LifecycleActions(
            string name,
            string startLabel,
            Func<(int Start, int Stop, int Restart)> readAvailability,
            Func<Task> start,
            Func<Task> stop,
            Func<Task> restart)
        {
            const double buttonSpacing = 4;
            const string startBrush = "YardPositive";
            const string stopBrush = "YardDanger";
            const string restartBrush = "YardAccent";
            var startAction = ActionButton(startLabel, "Play", startBrush, start, static availability => availability.Start);
            var stopAction = ActionButton("Stop", InterfaceIcon.StopAction, stopBrush, stop, static availability => availability.Stop);
            var restartAction = ActionButton("Restart", "Refresh", restartBrush, restart, static availability => availability.Restart);
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = buttonSpacing,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { startAction.Button, restartAction.Button, stopAction.Button }
            };
            return (panel, Update);

            void Update((int Start, int Stop, int Restart) availability)
            {
                startAction.Update(availability.Start);
                stopAction.Update(availability.Stop);
                restartAction.Update(availability.Restart);
            }

            (Button Button, Action<int> Update) ActionButton(
                string label, string icon, string brush, Func<Task> execute,
                Func<(int Start, int Stop, int Restart), int> countTargets)
            {
                var actionName = $"{label} {name}";
                var button = Command(actionName, () => countTargets(readAvailability()) > 0 ? execute() : Task.CompletedTask);
                button.Padding = new Thickness(TreeActionPadding);
                var glyph = InterfaceIcon.Create(icon);
                glyph.Bind(ContentControl.ForegroundProperty, new DynamicResourceExtension(brush));
                var countLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Classes = { "secondary" } };
                button.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = buttonSpacing,
                    Children = { TreeActionIcon(glyph), countLabel }
                };
                button.IsVisible = false;
                Avalonia.Automation.AutomationProperties.SetName(button, actionName);
                return (button, UpdateCount);

                void UpdateCount(int count)
                {
                    button.IsVisible = count > 0;
                    var number = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (countLabel.Text != number)
                    {
                        countLabel.Text = number;
                        Avalonia.Automation.AutomationProperties.SetName(button, $"{actionName} ({number})");
                    }
                }
            }
        }

        static DockPanel CatalogRowLabel(Control icon, string name, Control status)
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
            return new DockPanel { Children = { glyph, new CatalogRowSummary(new TextBlock { Text = name }, status) } };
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
            activeCardUpdates.Clear();
            visibleCounts.Clear();
            visibleRoot = null;
            details.Children.Clear();
            if (detailPage.Children.Count > 1)
            {
                detailPage.Children.RemoveAt(1);
            }
        }

        void ShowGroup(Group? group)
        {
            Select(group is null ? null : ManagedApplications.SelectionKey(group), group?.Id);
            if (group is not null)
            {
                var titleRow = DetailTitleRow(
                    group.Name,
                    group.Id,
                    CatalogIds.Local(group.Id),
                    "group ID",
                    $"Local group ID {CatalogIds.Local(group.Id)}."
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
                        source.Namespace is { } tipNamespace ? $"{source.Path}  {tipNamespace}" : source.Path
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
            var apps = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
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
                DesktopApp.SetCommandHint(title, $"Show details for {target.Name ?? CatalogIds.Local(target.Id)}.");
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

                visibleStatuses.Add(entry.Id, UpdateStatus);
                UpdateStatus(applications!.ReadRuntime(entry.Id));

                void UpdateStatus(RunSnapshot? snapshot)
                {
                    var glyph = ShowStatus(status, snapshot, target.RunApplication, owner?.Runtime);
                    if (updateGlyph is not null)
                    {
                        updateGlyph(glyph);
                        var name = target.Name ?? CatalogIds.Local(target.Id);
                        Avalonia.Automation.AutomationProperties.SetName(title, $"{name}, {status.Text}");
                        DesktopApp.SetCommandHint(title, $"Show details for {name}. {StatusHint(status, snapshot, false)}");
                    }
                }

                Control? commands = null;
                if (owner?.Runtime is { } runtime)
                {
                    var current = runtime.Get(entry.Id);
                    var toggle = new Button { Classes = { "command" } };
                    var browser = new HyperlinkButton { Content = InterfaceIcon.Label("Link", "Open URL"), IsVisible = false };
                    Avalonia.Automation.AutomationProperties.SetName(browser, "Open URL");
                    var hasUrl = Uri.TryCreate(target.Url, UriKind.Absolute, out var url) &&
                                 (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
                    if (hasUrl && url is not null)
                    {
                        browser.NavigateUri = url;
                        DesktopApp.SetCommandHint(browser, $"Open {url.AbsoluteUri} in your browser.");
                    }

                    var busy = false;
                    Update(current);
                    // Card updates are scoped to the selected overview.
                    activeCardUpdates.Add(entry.Id, Update);
                    toggle.Click += async (_, _) =>
                    {
                        if (busy || runtime.Get(entry.Id) is not { } snapshot)
                        {
                            return;
                        }

                        busy = true;
                        Update(snapshot);
                        try
                        {
                            if (snapshot.CanStop)
                            {
                                await runtime.StopAsync(entry.Id);
                            }
                            else if (snapshot.CanStart)
                            {
                                await runtime.StartAsync(entry.Id);
                            }
                        }
                        finally
                        {
                            busy = false;
                            Update(runtime.Get(entry.Id));
                        }
                    };
                    commands = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 7, Children = { toggle, browser }
                    };

                    void Update(RunSnapshot? snapshot)
                    {
                        var stopping = snapshot?.CanStop == true || snapshot?.State == ProcessState.Stopping;
                        var action = stopping ? "Stop" : target.RunApplication ? "Start" : "Run";
                        if (Avalonia.Automation.AutomationProperties.GetName(toggle) != action)
                        {
                            InterfaceIcon.SetButtonLabel(toggle, stopping ? InterfaceIcon.StopAction : "Play", action);
                        }

                        toggle.IsEnabled = !busy && (snapshot?.CanStart == true || snapshot?.CanStop == true);
                        DesktopApp.SetCommandHint(
                            toggle,
                            busy ? "Command in progress." :
                            toggle.IsEnabled ? $"{action} {target.Name ?? CatalogIds.Local(target.Id)}." :
                            snapshot?.StatusHint ?? "This entry is unavailable."
                        );
                        browser.IsVisible = hasUrl && snapshot?.CanOpenUrl == true;
                    }
                }

                apps.Children.Add(
                    Card(
                        title,
                        label,
                        cardStatus,
                        prefix,
                        $"More actions for {target.Name ?? CatalogIds.Local(target.Id)}",
                        () => EntryMenu(entry, target, true),
                        commands
                    )
                );
            }

            var groups = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
            foreach (var (child, prefix) in groupRows)
            {
                var title = new Button();
                var groupTitle = GroupTitle(child);
                var label = InterfaceIcon.Label(GroupIcon(child), groupTitle, iconSize: CatalogItemIconSize);
                Avalonia.Automation.AutomationProperties.SetName(title, groupTitle);
                DesktopApp.SetCommandHint(title, $"Show the applications and groups in {child.Name}.");
                title.Click += (_, _) =>
                {
                    RevealGroup(child.Id);
                    ShowGroup(child);
                };
                groups.Children.Add(
                    Card(title, label, Counter(child.Id), prefix, $"More actions for {child.Name}", () => GroupMenu(child))
                );
            }

            AddCards("Applications", apps);
            AddCards("Groups", groups);
            if (overview.Children.Count == 0)
            {
                overview.Children.Add(
                    new Border { Classes = { "card" }, Child = DesktopApp.Text("No applications or groups here yet.") }
                );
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

            void AddCards(string heading, WrapPanel cards)
            {
                if (cards.Children.Count > 0)
                {
                    overview.Children.Add(new TextBlock { Text = heading, Classes = { "section-title" } });
                    overview.Children.Add(cards);
                }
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
        {
            var menu = new ContextMenu();
            if (group is not null && owner?.Runtime is { } runtime)
            {
                menu.Items.Add(MenuAction("Start group", "Play", () => runtime.StartFolderAsync(group.Id)));
                menu.Items.Add(MenuAction("Stop group", InterfaceIcon.StopAction, () => runtime.StopFolderAsync(group.Id)));
                menu.Items.Add(MenuAction("Restart active", "Refresh", () => runtime.RestartActiveAsync(group.Id)));
                menu.Items.Add(new Separator());
            }

            var groupId = group?.Id;
            menu.Items.Add(MenuAction(createApplicationLabel, "Add", () => CreateAsync(CreationKind.Application, groupId)));
            menu.Items.Add(MenuAction(createGroupLabel, "Add", () => CreateAsync(CreationKind.Group, groupId)));
            var addLink = MenuAction(addLinkLabel, "Link", () => CreateAsync(CreationKind.Link, groupId));
            addLink.IsEnabled = FindLinkTarget(groupId) is not null;
            menu.Items.Add(addLink);
            menu.Items.Add(new Separator());

            if (group is null)
            {
                menu.Items.Add(
                    GroupFileMenuAction(
                        createGroupFileLabel,
                        "GroupFileAdd",
                        () => RegisterGroupFileAsync(true),
                        createGroupFileHint
                    )
                );
                menu.Items.Add(
                    GroupFileMenuAction(
                        linkGroupFileLabel,
                        "GroupFileLink",
                        () => RegisterGroupFileAsync(false),
                        linkGroupFileHint
                    )
                );
                return menu;
            }

            menu.Items.Add(MenuAction("Edit group", "Edit", () => EditGroupAsync(group, group.Id)));
            if (store?.GetGroupFile(group.Id) is { } source && source.RootId == group.Id)
            {
                menu.Items.Add(
                    GroupFileMenuAction("Reload", "Refresh", () => ChangeLinkedGroupAsync(source, true), reloadGroupFileHint)
                );
            }

            menu.Items.Add(MenuAction(deleteGroupLabel, "Trash", () => DeleteGroupAsync(group), danger: true));
            return menu;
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

            var message = linkedRoot is null
                ? $"Delete {group.Name} and all its contents? Apps being deleted will stop."
                : $"Remove {group.Name} and all its contents from this catalog? Its apps will stop. The file will stay on disk.\n{linkedRoot.Path}";
            if (await this._shell!.ShowPromptAsync(deleteGroupLabel, DesktopApp.Text(message), "Delete"))
            {
                await ChangeCatalogAsync(() => runtime.DeleteGroupAsync(group.Id));
            }
        }

        ContextMenu EntryMenu(Entry entry, Entry target, bool lifecycle)
        {
            var isLink = entry.TargetId is not null;
            var menu = new ContextMenu();
            if (lifecycle && owner?.Runtime is { } runtime)
            {
                menu.Items.Add(
                    MenuAction(
                        target.RunApplication ? "Start" : "Run",
                        "Play",
                        () => runtime.StartAsync(entry.Id),
                        () => runtime.Get(entry.Id)?.CanStart == true ? null : "This application cannot start now."
                    )
                );
                menu.Items.Add(
                    MenuAction(
                        "Stop",
                        InterfaceIcon.StopAction,
                        () => runtime.StopAsync(entry.Id),
                        () => runtime.Get(entry.Id)?.CanStop == true ? null : "There is no active work to stop."
                    )
                );
                menu.Items.Add(
                    MenuAction(
                        "Restart",
                        "Refresh",
                        () => runtime.RestartAsync(entry.Id),
                        () => runtime.Get(entry.Id)?.CanRestart == true ? null : "This application cannot restart now."
                    )
                );
                menu.Items.Add(new Separator());
                menu.Items.Add(
                    MenuAction(
                        isLink ? "Edit link" : "Edit application",
                        "Edit",
                        () => isLink ? EditLinkAsync(entry, entry.Id) : EditApplicationAsync(entry, entry.Id)
                    )
                );
            }

            if (!isLink)
            {
                menu.Items.Add(
                    MenuAction(
                        "Create link",
                        "Link",
                        () => EditLinkAsync(
                            new(Guid.NewGuid().ToString("N"), null, entry.Id, new(entry.GroupBehavior?.GroupId), []),
                            null
                        )
                    )
                );
            }

            menu.Items.Add(
                MenuAction(
                    isLink ? "Copy link" : "Copy application",
                    "Copy",
                    () => ChangeCatalogAsync(() => store!.CopyEntryAsync(entry.Id, entry.GroupBehavior?.GroupId))
                )
            );
            menu.Items.Add(MenuAction("Copy to group…", "Copy", () => CopyToGroupAsync(entry)));
            menu.Items.Add(
                MenuAction(
                    isLink ? "Delete link" : "Delete application",
                    "Trash",
                    async () =>
                    {
                        if (!await CheckGroupSourceAsync(entry.Id))
                        {
                            return;
                        }

                        var description = isLink
                            ? $"Delete link {CatalogIds.Local(entry.Id)}? Its target is kept."
                            : $"Delete {entry.Name}? Links to this application will also be removed.";
                        if (await this._shell!.ShowPromptAsync(
                                "Delete definition",
                                DesktopApp.Text(description),
                                "Delete",
                                actionHint: description
                            ) && owner?.Runtime is { } runtime)
                        {
                            await ChangeCatalogAsync(() => runtime.DeleteEntryAsync(entry.Id));
                        }
                    },
                    () => owner?.Runtime is not { } manager ? "The manager is unavailable." :
                        isLink || manager.Get(entry.Id)?.CanStart == true ? null : "Stop the application before deleting it.",
                    danger: true
                )
            );
            return menu;
        }

        void ShowDetails(Entry entry, Entry target)
        {
            Select(ManagedApplications.SelectionKey(entry), entry.Id);
            var isLink = entry.TargetId is not null;
            var titleRow = DetailTitleRow(
                target.Name ?? CatalogIds.Local(target.Id),
                entry.Id,
                isLink ? $"{CatalogIds.Local(entry.Id)} > {CatalogIds.Local(target.Id)}" : CatalogIds.Local(entry.Id),
                isLink ? "link ID" : "application ID",
                isLink
                    ? $"Link ID {CatalogIds.Local(entry.Id)} points to application ID {CatalogIds.Local(target.Id)}."
                    : $"Local application ID {CatalogIds.Local(entry.Id)}."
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

            if (owner?.Runtime is { } runtime)
            {
                var lifecycle = new Button[]
                {
                    DesktopApp.Command(
                        target.RunApplication ? "Start" : "Run",
                        async () => await runtime.StartAsync(entry.Id),
                        () => runtime.Get(entry.Id) is { } state
                            ? state.CanStart ? null : "This application already has work in progress."
                            : "This entry is unavailable.",
                        hint:
                        () => $"{(target.RunApplication ? "Start" : "Run")} {target.Name ?? CatalogIds.Local(target.Id)}."
                    ),
                    DesktopApp.Command(
                        "Stop",
                        () => runtime.StopAsync(entry.Id),
                        () => runtime.Get(entry.Id) is { } state
                            ? state.CanStop ? null :
                            state.State == ProcessState.Stopping ? "Stop is already in progress." :
                            "There is no active work to stop."
                            : "This entry is unavailable.",
                        hint: () => $"Stop active work for {target.Name ?? CatalogIds.Local(target.Id)}."
                    ),
                    DesktopApp.Command(
                        "Restart",
                        async () => await runtime.RestartAsync(entry.Id),
                        () => runtime.Get(entry.Id) is { } state
                            ? state.CanRestart ? null :
                            state.IsScheduled ? "Wait for pending work to finish before restarting." :
                            "Stop is still in progress."
                            : "This entry is unavailable.",
                        hint: () => $"Stop and restart {target.Name ?? CatalogIds.Local(target.Id)}."
                    )
                };
                lifecycle[0].Classes.Add("accent");
                InterfaceIcon.SetButtonLabel(lifecycle[0], "Play", target.RunApplication ? "Start" : "Run", onAccent: true);
                InterfaceIcon.SetButtonLabel(lifecycle[1], InterfaceIcon.StopAction, "Stop");
                InterfaceIcon.SetButtonLabel(lifecycle[2], "Refresh", "Restart");
                foreach (var button in lifecycle)
                {
                    actions.Children.Add(button);
                }

                var output = new RuntimeOutputPanel(runtime, entry.Id, target);
                Grid.SetColumn(output.StatusBadge, 1);
                titleRow.Children.Add(output.StatusBadge);
                Grid.SetRow(output, 1);
                detailPage.Children.Add(output);
            }

            var editLabel = isLink ? "Edit link" : "Edit application";
            var edit = DesktopApp.Command(
                editLabel,
                () => isLink ? EditLinkAsync(entry, entry.Id) : EditApplicationAsync(entry, entry.Id),
                hint: ()
                    => $"Open the {(isLink ? "link" : "application")} editor for {target.Name ?? CatalogIds.Local(target.Id)}."
            );
            InterfaceIcon.SetButtonLabel(edit, "Edit", editLabel);
            actions.Children.Add(edit);
            actions.Children.Add(
                MenuButton($"More actions for {target.Name ?? CatalogIds.Local(target.Id)}", EntryMenu(entry, target, false))
            );
            foreach (var action in actions.Children)
            {
                action.VerticalAlignment = VerticalAlignment.Center;
            }
        }

        Grid DetailTitleRow(string name, string id, string displayId, string idLabel, string identityHint)
        {
            var title = PageTitle(name);
            title.TextWrapping = TextWrapping.NoWrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(title, title.Text);
            title.VerticalAlignment = VerticalAlignment.Center;
            var titleRow = new Grid
            {
                ColumnDefinitions = new("*,Auto,Auto,Auto"),
                ColumnSpacing = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { title }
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
            var copyId = ClipboardButton.Create($"Copy {idLabel}", $"Copy the {idLabel} for automation.", () => id);
            Grid.SetColumn(copyId, 3);
            titleRow.Children.Add(copyId);
            return titleRow;
        }

        WrapPanel GroupActions(Group? group)
        {
            var groupId = group?.Id;
            var actions = new WrapPanel { ItemSpacing = 7, LineSpacing = 7 };
            AddCreateButton(createApplicationLabel, CreationKind.Application);
            AddCreateButton(createGroupLabel, CreationKind.Group);
            AddCreateButton(addLinkLabel, CreationKind.Link);
            if (group is null && store is not null)
            {
                actions.Children.Add(
                    GroupFileCommand(
                        createGroupFileLabel,
                        "GroupFileAdd",
                        () => RegisterGroupFileAsync(true),
                        createGroupFileHint
                    )
                );
                actions.Children.Add(
                    GroupFileCommand(linkGroupFileLabel, "GroupFileLink", () => RegisterGroupFileAsync(false), linkGroupFileHint)
                );
                foreach (var failed in store.GroupFiles.Where(static file => file.Error is not null))
                {
                    actions.Children.Add(DesktopApp.Text($"{failed.Path}: {failed.Error}"));
                    actions.Children.Add(
                        GroupFileCommand(
                            "Reload",
                            "Refresh",
                            () => ChangeLinkedGroupAsync(failed, true),
                            "Try loading the group file again after fixing the error."
                        )
                    );
                    actions.Children.Add(
                        GroupFileCommand(
                            "Unlink",
                            "Link",
                            () => ChangeLinkedGroupAsync(failed, false),
                            "Remove the failed reference from the catalog and keep the file on disk."
                        )
                    );
                }
            }

            if (owner?.Runtime is { } runtime)
            {
                AddLifecycleCommand(
                    "Play",
                    groupId is null ? "Start all" : "Start group",
                    async () => await runtime.StartFolderAsync(groupId)
                );
                AddLifecycleCommand(InterfaceIcon.StopAction, groupId is null ? "Stop all" : "Stop group", () => runtime.StopFolderAsync(groupId));
                AddLifecycleCommand("Refresh", "Restart active", async () => await runtime.RestartActiveAsync(groupId));
            }

            if (group is not null && store?.GetGroupFile(group.Id) is { } linked && linked.RootId == group.Id)
            {
                actions.Children.Add(
                    GroupFileCommand(
                        "Edit group",
                        "Edit",
                        () => EditGroupAsync(group, group.Id),
                        "Edit the group name, options, and preparation steps in the linked file."
                    )
                );
                actions.Children.Add(
                    GroupFileCommand("Reload", "Refresh", () => ChangeLinkedGroupAsync(linked, true), reloadGroupFileHint)
                );
            }
            else if (group is not null)
            {
                var edit = DesktopApp.Command(
                    "Edit group",
                    () => EditGroupAsync(group, group.Id),
                    hint: () => $"Open the group editor for {group.Name}."
                );
                InterfaceIcon.SetButtonLabel(edit, "Edit", "Edit group");
                actions.Children.Add(edit);
            }

            if (group is not null)
            {
                var delete = DesktopApp.Command(
                    deleteGroupLabel,
                    () => DeleteGroupAsync(group),
                    hint: () => $"Stop apps being deleted and remove {group.Name} and all its contents from the catalog."
                );
                delete.Classes.Add("danger");
                InterfaceIcon.SetButtonLabel(delete, "Trash", deleteGroupLabel);
                actions.Children.Add(delete);
            }

            return actions;

            void AddLifecycleCommand(string icon, string label, Func<Task> execute)
            {
                var button = DesktopApp.Command(label, execute, hint: () => $"{label} in {group?.Name ?? rootName}.");
                InterfaceIcon.SetButtonLabel(button, icon, label);
                actions.Children.Add(button);
            }

            void AddCreateButton(string label, CreationKind kind)
            {
                var button = new Button
                {
                    IsEnabled = store is not null && (kind != CreationKind.Link || FindLinkTarget(groupId) is not null),
                    Classes = { "command" }
                };
                button.Classes.Set("accent", kind == CreationKind.Application);
                InterfaceIcon.SetButtonLabel(
                    button,
                    kind == CreationKind.Link ? "Link" : "Add",
                    label,
                    onAccent: kind == CreationKind.Application
                );
                DesktopApp.SetCommandHint(
                    button,
                    button.IsEnabled ? $"{label} in {group?.Name ?? rootName}." :
                    store is null ? "The catalog is unavailable." : "Create an application before adding a link."
                );

                actions.Children.Add(button);
                button.Click += async (_, _) => await CreateAsync(kind, groupId);
            }
        }

        Entry? FindLinkTarget(string? groupId) => store?.Current.Applications.FirstOrDefault(entry
            => entry.TargetId is null && store.GetGroupFile(entry.Id)?.Path == store.GetGroupFile(groupId)?.Path
        );

        async Task CreateAsync(CreationKind kind, string? groupId)
        {
            if (store is null)
            {
                return;
            }

            var id = Guid.NewGuid().ToString("N");
#pragma warning disable CS8524 // The dashboard passes only defined creation kinds.
            await (kind switch
            {
                CreationKind.Group => EditGroupAsync(new(id, "", new(groupId), []), null),
                CreationKind.Link => FindLinkTarget(groupId) is { } target
                    ? EditLinkAsync(new(id, null, target.Id, new(groupId), []), null)
                    : Task.CompletedTask,
                CreationKind.Application => EditApplicationAsync(
                    new(
                        id,
                        "",
                        null,
                        new(groupId),
                        [],
                        LaunchStep: new(
                            "launch",
                            "Launch",
                            null,
                            [],
                            store.GetGroupFile(groupId) is null ? null : CatalogStore.ConfigDirectoryToken
                        )
                    ),
                    null
                )
            });
#pragma warning restore CS8524
        }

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
                await this._shell!.ShowPromptAsync(
                    "Catalog change failed",
                    DesktopApp.Text(exception.Message),
                    "Close",
                    showCancel: false,
                    actionHint: "Dismiss the catalog change error."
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
            this.ShowPage(window, dialog);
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
            this.ShowPage(window, dialog);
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
            this.ShowPage(window, dialog);
        }

        string GroupIcon(Group group)
            => store?.GetGroupFile(group.Id)?.RootId == group.Id ? "LinkedFolder" : "Folder";

        async Task CopyToGroupAsync(Entry entry)
        {
            if (store is null)
            {
                return;
            }

            var groups = store.Current.Groups.Where(group => entry.TargetId is null ||
                                                             store.GetGroupFile(group.Id)?.RegistrationId ==
                                                             store.GetGroupFile(entry.TargetId)?.RegistrationId
                )
                .ToArray();
            var labels = groups.Select(group => $"{group.Name} ({CatalogIds.Local(group.Id)})").ToList();
            var allowRoot = entry.TargetId is null || store.GetGroupFile(entry.TargetId) is null;
            if (allowRoot)
            {
                labels.Insert(0, "All applications");
            }

            var choice = new ComboBox { ItemsSource = labels, SelectedIndex = 0 };
            var body = new StackPanel
            {
                Spacing = 8,
                Children = { new FieldLabel(choice, "Destination group", "The group where the copy will appear."), choice }
            };
            if (await this._shell!.ShowPromptAsync("Copy to group", body, "Copy", () => choice.SelectedIndex >= 0))
            {
                var index = choice.SelectedIndex - (allowRoot ? 1 : 0);
                await ChangeCatalogAsync(() => store.CopyEntryAsync(entry.Id, index < 0 ? null : groups[index].Id));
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
            if (owner?.Runtime is { } runtime && await this._shell!.ShowPromptAsync(
                    "Group file changed",
                    DesktopApp.Text(changed.Message),
                    "Stop apps and reload"
                ))
            {
                await ChangeCatalogAsync(() => runtime.ReloadGroupFileAsync(changed.RegistrationId));
            }
        }

        async Task ChangeLinkedGroupAsync(LinkedGroupFile source, bool reload)
        {
            if (owner?.Runtime is not { } runtime || !await this._shell!.ShowPromptAsync(
                    reload ? "Reload linked group" : "Unlink group",
                    DesktopApp.Text(source.Path),
                    reload ? "Stop apps and reload" : "Stop apps and unlink"
                ))
            {
                return;
            }

            await ChangeCatalogAsync(() => reload
                ? runtime.ReloadGroupFileAsync(source.RegistrationId)
                : runtime.UnlinkGroupFileAsync(source.RegistrationId)
            );
        }

        async Task RegisterGroupFileAsync(bool create)
        {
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
                        "A prefix for the IDs defined in this group file.",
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
            if (await this._shell!.ShowPromptAsync(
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
                    }
                ))
            {
                if (create && File.Exists(path.Text!))
                {
                    if (await this._shell!.ShowPromptAsync(
                            "Group file already exists",
                            DesktopApp.Text(path.Text!),
                            "Link existing file"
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

        static MenuItem GroupFileMenuAction(string label, string icon, Func<Task> execute, string hint)
        {
            var item = MenuAction(label, icon, execute);
            ToolTip.SetTip(item, hint);
            return item;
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
#pragma warning disable CS8524 // Runtime snapshots contain only defined process states.
        var (style, glyph) = state switch
        {
            ProcessState.Stopped => ("stopped", "Stop"),
            ProcessState.Running => ("running", "StatusDot"),
            ProcessState.Completed => ("running", "Check"),
            ProcessState.WaitingAfterSuccess => ("waiting", "Pause"),
            ProcessState.Preparing or ProcessState.CleaningUp or ProcessState.WaitingForLock or ProcessState.AwaitingStartupKeyword or ProcessState.Processing or ProcessState.Stopping => (
                "transition", "Refresh"),
            ProcessState.Failed or ProcessState.PreparationTimedOut or ProcessState.WaitingAfterFailure or ProcessState.StartupTimedOut => ("failed", "Failure")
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
#pragma warning restore CS8524
        label.Text = RuntimeStatusLabels.ElapsedText(runtime, snapshot, runApplication) is { } elapsed
            ? $"{text} · {elapsed}"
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

    private static Border Card(
        Button navigation, Control title, Control status, Control prefix, string menuLabel, Func<ContextMenu> createMenu,
        Control? commands = null)
    {
        const double tileWidth = 282;
        const double menuSpace = 42;
        const double commandSpace = 38;
        const double prefixSpacing = 4;
        prefix.MinWidth = StartupPrefixMinWidth;
        prefix.Margin = new Thickness(0, 0, prefixSpacing, 0);
        DockPanel.SetDock(prefix, Dock.Left);
        var heading = new DockPanel
        {
            Margin = new Thickness(0, 0, menuSpace, 0),
            Children = { prefix, title }
        };
        navigation.Classes.Add("overview-tile-body");
        navigation.Content = new StackPanel { Spacing = 10, Children = { heading, status } };
        navigation.Padding = new Thickness(16, 16, 16, commands is null ? 16 : 16 + commandSpace);
        var menu = MenuButton(menuLabel, createMenu(), compact: true);
        menu.HorizontalAlignment = HorizontalAlignment.Right;
        menu.VerticalAlignment = VerticalAlignment.Top;
        menu.Margin = new Thickness(0, 8, 8, 0);
        var surface = new Grid { Children = { navigation, menu } };
        if (commands is not null)
        {
            commands.HorizontalAlignment = HorizontalAlignment.Left;
            commands.VerticalAlignment = VerticalAlignment.Bottom;
            commands.Margin = new Thickness(16, 0, 16, 12);
            surface.Children.Add(commands);
        }

        var contextMenu = createMenu();
        contextMenu.Placement = PlacementMode.Pointer;
        contextMenu.PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipX |
                                                    PopupPositionerConstraintAdjustment.FlipY |
                                                    PopupPositionerConstraintAdjustment.SlideX |
                                                    PopupPositionerConstraintAdjustment.SlideY;
        return new Border
        {
            Classes = { "card", "overview-tile" },
            Padding = new Thickness(0),
            Width = tileWidth,
            Child = surface,
            ContextMenu = contextMenu
        };
    }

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
        DesktopApp.SetCommandHint(button, $"Open {char.ToLowerInvariant(label[0])}{label[1..]}.");
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        button.Click += (_, _) => menu.Open(button);
        return button;
    }

    private static MenuItem MenuAction(
        string label,
        string icon,
        Func<Task> execute,
        Func<string?>? unavailable = null,
        bool danger = false)
    {
        var item = new MenuItem { Header = label, Icon = InterfaceIcon.Create(icon) };
        item.Classes.Set("danger", danger);
        if (unavailable is not null)
        {
            item.AttachedToVisualTree += (_, _) =>
            {
                var reason = unavailable();
                item.IsEnabled = reason is null;
                ToolTip.SetShowOnDisabled(item, true);
                ToolTip.SetTip(item, reason);
            };
        }

        item.Click += async (_, _) =>
        {
            if (unavailable?.Invoke() is null)
            {
                await execute();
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

    private enum CreationKind
    {
        Application,
        Group,
        Link
    }
}
