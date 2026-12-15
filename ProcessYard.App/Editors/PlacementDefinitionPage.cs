using ProcessYard.App.Actions;
using Avalonia;
using Avalonia.Controls;
using ProcessYard.App.Actions.Services;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class PlacementDefinitionPage : WorkspacePage
{
    private const double MultilineFieldMinHeight = 65;

    internal PlacementDefinitionPage(
        Catalog catalog,
        Group group,
        Func<Group, string?, Task<string?>> save,
        LinkedGroupFile? source) : this(
        "Group",
        group.Id,
        new PlacementFields(catalog: catalog, placement: group.GroupBehavior, autoStart: group.AutoStart, groupId: group.Id),
        source?.Namespace,
        source?.RootId == group.Id
    )
    {
        var nameFields = new StackPanel { Spacing = EditFormSpacing.LabelSpacing };
        var idFields = new StackPanel { Spacing = EditFormSpacing.LabelSpacing };
        var name = Field(nameFields, "Name", group.Name, "The name shown for this group in the catalog.", required: true);
        this.AddIdField(idFields, source?.Namespace);
        var identity = new Grid
        {
            ColumnDefinitions = new("*,*"),
            ColumnSpacing = EditFormSpacing.SectionSpacing,
            Children = { nameFields, idFields }
        };
        Grid.SetColumn(idFields, 1);
        if (this._namespace is not null)
        {
            identity.Margin = EditFormSpacing.BeforeField;
        }

        this._fields.Children.Add(identity);
        _ = new FieldFeedback(
            nameFields,
            name,
            () =>
            {
                var value = name.Text?.Trim();
                if (string.IsNullOrEmpty(value))
                {
                    return "Enter a group name.";
                }

                return catalog.Groups.Any(other
                    => !StringComparer.OrdinalIgnoreCase.Equals(other.Id, group.Id) &&
                       StringComparer.OrdinalIgnoreCase.Equals(other.Name.Trim(), value)
                )
                    ? "Enter a unique group name."
                    : null;
            },
            static () => { }
        );
        var description = Field(
            this._fields,
            "Description",
            group.Description,
            "Optional notes about this group.",
            required: false,
            multiline: true
        );
        this._fields.Children.Add(this._placement);
        var environment = Field(
            this._fields,
            "Environment variables",
            EnvironmentFields.Format(group.Environment),
            "Enter one NAME=value per line for apps in this group and its subgroups. Remove a line to let the nearest ancestor's value apply. Use NAME= to override it with an empty value.",
            required: false,
            multiline: true
        );
        _ = new FieldFeedback(
            this._fields,
            environment,
            () => EnvironmentFields.TryRead(environment.Text, group.Environment, out _)
                ? null
                : EnvironmentFields.InvalidOverride,
            static () => { }
        );
        var preparation = new PreparationFields(
            group.PreparationSteps,
            source is null ? null : CatalogStore.ConfigDirectoryToken
        );
        preparation.Margin = EditFormSpacing.BeforeField;
        this._fields.Children.Add(preparation);
        this.AddSave(() =>
            {
                if (!EnvironmentFields.TryRead(environment.Text, group.Environment, out var variables))
                {
                    return Task.FromResult<string?>(EnvironmentFields.InvalidOverride);
                }

                return save(
                    group with
                    {
                        Id = CatalogIds.Qualify(source?.Namespace, this._id.Text?.Trim() ?? ""),
                        Name = name.Text?.Trim() ?? "",
                        Description = string.IsNullOrWhiteSpace(description.Text) ? null : description.Text.Trim(),
                        GroupBehavior = this._placement.Value,
                        AutoStart = this._placement.AutoStart,
                        PreparationSteps = preparation.Read(),
                        Environment = variables
                    },
                    this._namespace?.Text?.Trim() ?? ""
                );
            }
        );
    }

    internal PlacementDefinitionPage(Catalog catalog, Entry link, Func<Entry, Task<string?>> save, string? groupNamespace = null)
        : this("Link", link.Id, new PlacementFields(catalog, link.GroupBehavior, null), groupNamespace)
    {
        this.AddIdField(this._fields, groupNamespace);
        this._fields.Children.Add(this._placement);
        var choices = catalog.Applications.Where(static entry => entry.TargetId is null)
            .Select(static entry => new TargetChoice(entry.Id, $"{entry.Name} ({CatalogIds.Local(entry.Id)})"))
            .ToArray();
        var target = new ComboBox { ItemsSource = choices };
        target.SelectedItem
            = choices.FirstOrDefault(choice => StringComparer.OrdinalIgnoreCase.Equals(choice.Id, link.TargetId)) ??
              choices.FirstOrDefault();
        this._fields.Children.Add(
            new FieldLabel(
                target,
                "Target application",
                "Choose the existing app the link points to. Opening the link shows the target's details and output, and its run controls act on that target.",
                required: true
            ) { Margin = EditFormSpacing.BeforeField }
        );
        this._fields.Children.Add(target);
        this.AddSave(() => save(
                link with
                {
                    Id = CatalogIds.Qualify(groupNamespace, this._id.Text?.Trim() ?? ""),
                    TargetId = (target.SelectedItem as TargetChoice)?.Id ?? "",
                    GroupBehavior = this._placement.Value
                }
            )
        );
    }

    private readonly StackPanel _fields = new() { Margin = new Thickness(20), Spacing = EditFormSpacing.LabelSpacing };
    private readonly string _title;
    private readonly TextBox _id;
    private readonly TextBox? _namespace;
    private readonly PlacementFields _placement;

    private PlacementDefinitionPage(
        string title,
        string id,
        PlacementFields placement,
        string? groupNamespace,
        bool editNamespace = false)
    {
        this._title = $"{title} definition";
        this._id = new TextBox { Text = CatalogIds.Local(id) };
        if (editNamespace)
        {
            this._namespace = Field(
                this._fields,
                "Namespace",
                groupNamespace ?? "",
                "Prefix IDs from this file so they can coexist with the same local IDs in other files.",
                required: false
            );
        }

        this._placement = placement;
    }

    private void AddIdField(Panel panel, string? groupNamespace)
    {
        AddField(
            panel,
            this._id,
            "ID",
            "Use a unique catalog ID. Allowed characters are letters, digits, dots, underscores, and hyphens.",
            required: true
        );
        _ = new FieldFeedback(
            panel,
            this._id,
            () => CatalogValidation.IsValidId(this._id.Text?.Trim() ?? "")
                ? null
                : "Enter an ID using letters, digits, dots, underscores, or hyphens.",
            static () => { }
        );
        var index = panel.Children.IndexOf(this._id);
        panel.Children.RemoveAt(index);
        panel.Children.Insert(index, DefinitionIdField.WithPrefix(this._id, groupNamespace, this._namespace));
    }

    private static TextBox Field(
        Panel panel,
        string label,
        string? value,
        string hint,
        bool required,
        bool multiline = false)
    {
        var field = new TextBox { Text = value, AcceptsReturn = multiline, MinHeight = multiline ? MultilineFieldMinHeight : 0 };
        AddField(panel, field, label, hint, required);
        return field;
    }

    private static void AddField(Panel panel, TextBox field, string label, string hint, bool required)
    {
        panel.Children.Add(
            new FieldLabel(field, label, hint, required)
            {
                Margin = panel.Children.Count == 0 ? default : EditFormSpacing.BeforeField
            }
        );
        panel.Children.Add(field);
    }

    private void AddSave(Func<Task<string?>> execute)
    {
        var message = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "Save", IsDefault = true };
        this.BuildPage(this._title, new ScrollViewer { Content = FormCard(this._fields) }, save, message);
        this.TrackChanges(this._fields);
        save.Click += async (_, _) => await DefinitionEditorActions.SaveAsync(
            SaveAsync,
            saving =>
            {
                this.IsSaving = saving;
                save.IsEnabled = !saving;
            }
        );

        async Task SaveAsync()
        {
            try
            {
                if (!CatalogValidation.IsValidId(this._id.Text?.Trim() ?? "") ||
                    (!string.IsNullOrWhiteSpace(this._namespace?.Text) &&
                     !CatalogValidation.IsValidId(this._namespace.Text.Trim())))
                {
                    message.Text = "Use letters, digits, dots, underscores, or hyphens in the ID and optional namespace.";
                    return;
                }

                var error = await execute();
                if (error is null)
                {
                    this.IsSaving = false;
                    this.Finish(true);
                }
                else
                {
                    message.Text = error;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
                                                  or CatalogValidationException or InvalidDataException
                                                  or InvalidOperationException)
            {
                message.Text = exception.Message;
            }
        }
    }

    private sealed record TargetChoice(string Id, string Label)
    {
        public override string ToString() => this.Label;
    }
}