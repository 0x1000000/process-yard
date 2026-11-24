using Avalonia;
using Avalonia.Controls;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class PlacementDefinitionPage : WorkspacePage
{
    internal PlacementDefinitionPage(
        Catalog catalog,
        Group group,
        Func<Group, string?, Task<string?>> save,
        LinkedGroupFile? source) : this(
        "Group",
        group.Id,
        new PlacementFields(catalog, group.GroupBehavior, group.Id),
        source?.Namespace,
        source?.RootId == group.Id
    )
    {
        var name = this.Field("Name", group.Name, "The name shown for this group in the catalog.", required: true);
        _ = new FieldFeedback(
            this._fields,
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
        var preparation = new PreparationFields(
            group.PreparationSteps,
            source is null ? null : CatalogStore.ConfigDirectoryToken
        );
        preparation.Margin = EditFormSpacing.BeforeField;
        this._fields.Children.Add(preparation);
        this.AddSave(() => save(
                group with
                {
                    Id = CatalogIds.Qualify(source?.Namespace, this._id.Text?.Trim() ?? ""),
                    Name = name.Text?.Trim() ?? "",
                    GroupBehavior = this._placement.Value,
                    PreparationSteps = preparation.Read()
                },
                this._namespace?.Text?.Trim() ?? ""
            )
        );
    }

    internal PlacementDefinitionPage(Catalog catalog, Entry link, Func<Entry, Task<string?>> save, string? groupNamespace = null)
        : this("Link", link.Id, new PlacementFields(catalog, link.GroupBehavior), groupNamespace)
    {
        var choices = catalog.Applications.Where(static entry => entry.TargetId is null)
            .Select(static entry => new TargetChoice(entry.Id, $"{entry.Name} ({CatalogIds.Local(entry.Id)})"))
            .ToArray();
        var target = new ComboBox { ItemsSource = choices };
        target.SelectedItem
            = choices.FirstOrDefault(choice => StringComparer.OrdinalIgnoreCase.Equals(choice.Id, link.TargetId)) ??
              choices.FirstOrDefault();
        this._fields.Children.Add(
            new FieldLabel(target, "Target application", "The application this shortcut opens.", required: true)
            {
                Margin = EditFormSpacing.BeforeField
            }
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
        if (editNamespace)
        {
            this._namespace = this.Field(
                "Namespace",
                groupNamespace ?? "",
                "A prefix for the IDs defined in this group file.",
                required: false
            );
        }

        this._id = this.Field("ID", CatalogIds.Local(id), "The unique ID used to reference this catalog item.", required: true);
        this._fields.Children.Remove(this._id);
        this._fields.Children.Add(DefinitionIdField.WithPrefix(this._id, groupNamespace, this._namespace));
        _ = new FieldFeedback(
            this._fields,
            this._id,
            () => CatalogValidation.IsValidId(this._id.Text?.Trim() ?? "")
                ? null
                : "Enter an ID using letters, digits, dots, underscores, or hyphens.",
            static () => { }
        );
        this._placement = placement;
        this._fields.Children.Add(placement);
    }

    private TextBox Field(string label, string value, string hint, bool required)
    {
        var field = new TextBox { Text = value };
        this._fields.Children.Add(
            new FieldLabel(field, label, hint, required)
            {
                Margin = this._fields.Children.Count == 0 ? default : EditFormSpacing.BeforeField
            }
        );
        this._fields.Children.Add(field);
        return field;
    }

    private void AddSave(Func<Task<string?>> execute)
    {
        var message = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "Save", IsDefault = true };
        this.BuildPage(this._title, new ScrollViewer { Content = FormCard(this._fields) }, save, message);
        this.TrackChanges(this._fields);
        save.Click += async (_, _) =>
        {
            this.IsSaving = true;
            save.IsEnabled = false;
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
            finally
            {
                this.IsSaving = false;
                save.IsEnabled = true;
            }
        };
    }

    private sealed record TargetChoice(string Id, string Label)
    {
        public override string ToString() => this.Label;
    }
}