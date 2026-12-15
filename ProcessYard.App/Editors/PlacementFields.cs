using Avalonia.Controls;
using ProcessYard.App.Workspace;
using ProcessYard.Core;

namespace ProcessYard.App.Editors;

internal sealed class PlacementFields : StackPanel
{
    private readonly ComboBox _parent = new();
    private readonly CheckBox _include = new() { Content = "Include in folder actions" };
    private readonly CheckBox _parallel = new() { Content = "Allow parallel start" };
    private readonly CheckBox _ignore = new();
    private readonly CheckBox? _autoStart;

    internal PlacementFields(Catalog catalog, Placement? placement, bool? autoStart, string? groupId = null)
    {
        placement ??= new();
        this.Spacing = EditFormSpacing.LabelSpacing;
        this.Margin = EditFormSpacing.BeforeField;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (groupId is not null)
        {
            var children = catalog.Groups.ToLookup(
                static group => group.GroupBehavior?.GroupId,
                StringComparer.OrdinalIgnoreCase
            );
            Exclude(groupId);

            void Exclude(string id)
            {
                if (!excluded.Add(id))
                {
                    return;
                }

                foreach (var child in children[id])
                {
                    Exclude(child.Id);
                }
            }
        }

        var choices = new List<Choice> { new(null, "Root") };
        choices.AddRange(
            catalog.Groups.Where(group => !excluded.Contains(group.Id))
                .Select(static group => new Choice(group.Id, $"{group.Name} ({CatalogIds.Local(group.Id)})"))
        );
        this._parent.ItemsSource = choices;
        this._parent.SelectedItem
            = choices.FirstOrDefault(choice => StringComparer.OrdinalIgnoreCase.Equals(choice.Id, placement.GroupId)) ??
              choices[0];
        this._include.IsChecked = placement.IncludeInFolderActions;
        this._parallel.IsChecked = placement.AllowParallelStart;
        this._ignore.IsChecked = placement.DisregardGroupSteps;
        this._ignore.Content = groupId is null ? "Disregard group preparation" : "Disregard ancestor preparation";
        this.Children.Add(
            new FieldLabel(
                this._parent,
                "Parent group",
                "Choose a group to contain this item, or select Root to place it at the top level."
            )
        );
        this.Children.Add(this._parent);
        this.Children.Add(
            FieldLabel.WithHelp(
                this._include,
                groupId is null
                    ? "Include this item when its group starts or restarts. Group Stop can still stop a running item when this is off."
                    : "Include this group when its parent starts, stops, or restarts. Stop All can still stop its running apps."
            )
        );
        this.Children.Add(
            FieldLabel.WithHelp(
                this._parallel,
                "Allow this item to start alongside other items in its group, without waiting for its turn in the sequential startup order."
            )
        );
        this.Children.Add(FieldLabel.WithHelp(this._ignore, "Skip preparation from ancestor groups when starting this item."));

        if (autoStart is { } enabled)
        {
            var topology = new CatalogTopology(catalog);
            var check = new CheckBox { Content = "Auto Start", IsChecked = enabled };
            this._autoStart = check;
            this.Children.Add(FieldLabel.WithHelp(check, "Start this item when ProcessYard starts."));
            this._parent.SelectionChanged += (_, _) => RefreshAutoStart();
            this._include.IsCheckedChanged += (_, _) => RefreshAutoStart();
            RefreshAutoStart();

            void RefreshAutoStart()
            {
                var ancestor = topology.AutoStartAncestor(this.Value);
                check.IsEnabled = ancestor is null;
                check.Content = ancestor is null ? "Auto Start" : $"Auto Start (started by {ancestor.Name})";
            }
        }
    }

    internal bool AutoStart => this._autoStart?.IsChecked == true;

    internal Placement Value => new(
        (this._parent.SelectedItem as Choice)?.Id,
        this._include.IsChecked == true,
        this._parallel.IsChecked == true,
        this._ignore.IsChecked == true
    );

    private sealed record Choice(string? Id, string Label)
    {
        public override string ToString() => this.Label;
    }
}