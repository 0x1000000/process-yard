using ProcessYard.App.Actions;
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Workspace;
using ProcessYard.Core;
using ProcessYard.Core.Validation;

namespace ProcessYard.App.Editors;

internal sealed class PreparationFields : StackPanel
{
    private readonly StackPanel _steps = new() { Spacing = EditFormSpacing.SectionSpacing };
    private readonly TextBlock _stepCount = new();
    private readonly List<StepFields> _items = [];
    private readonly string? _defaultDirectory;

    private readonly string _stepKind;

    internal PreparationFields(ImmutableArray<Preparation> initial, string? defaultDirectory = null, bool cleanup = false)
    {
        this._defaultDirectory = defaultDirectory;
        this._stepKind = cleanup ? "cleanup" : "preparation";
        this.Spacing = EditFormSpacing.SectionSpacing;
        this.Children.Add(this._stepCount);
        this.Children.Add(this._steps);

        if (!initial.IsDefault)
        {
            this._items.AddRange(initial.Select(static step => new StepFields(step)));
        }

        this.Rebuild();
    }

    internal event Action? Changed;

    internal int StepCount => this._items.Count;

    internal bool HasVisitedErrors => this._items.Any(static item => item.HasVisitedErrors);

    internal ImmutableArray<Preparation> Read() => this._items.Select(static fields => fields.Read()).ToImmutableArray();

    private void Add(int index)
    {
        var item = new StepFields(new(Guid.NewGuid().ToString("N"), "", "", WorkingDirectory: this._defaultDirectory));
        this._items.Insert(index, item);
        this.Rebuild();
        item.FocusName();
    }

    private void Rebuild()
    {
        this._stepCount.Text
            = this._items.Count == 1 ? $"1 {this._stepKind} step" : $"{this._items.Count} {this._stepKind} steps";
        this._steps.Children.Clear();
        for (var index = 0; index < this._items.Count; index++)
        {
            var position = index;
            var item = this._items[position];
            this._steps.Children.Add(this.CreateAddButton(position));
            var step = $"{this._stepKind} step {position + 1}";
            var up = CreateCommand(
                "ChevronDown",
                $"Move {step} up",
                position > 0 ? $"Move {step} one position earlier in the run order." : "This is already the first step.",
                rotation: new RotateTransform(180)
            );
            up.IsEnabled = position > 0;
            var down = CreateCommand(
                "ChevronDown",
                $"Move {step} down",
                position + 1 < this._items.Count
                    ? $"Move {step} one position later in the run order."
                    : "This is already the last step."
            );
            down.IsEnabled = position + 1 < this._items.Count;
            var duplicate = CreateCommand("Copy", $"Duplicate {step}", $"Insert a copy after {step}.");
            var remove = CreateCommand("Trash", $"Remove {step}", $"Remove {step} from this definition when you save.");
            up.Click += (_, _) => this.Execute(StepEditorActionId.MoveUp, position);
            down.Click += (_, _) => this.Execute(StepEditorActionId.MoveDown, position);
            duplicate.Click += (_, _) => this.Execute(StepEditorActionId.Duplicate, position);
            remove.Click += (_, _) => this.Execute(StepEditorActionId.Remove, position);
            item.Commands.Children.Clear();
            item.Commands.Children.Add(up);
            item.Commands.Children.Add(down);
            item.Commands.Children.Add(duplicate);
            item.Commands.Children.Add(remove);
            item.SetPosition(position + 1);
            item.Changed = () => this.Changed?.Invoke();
            this._steps.Children.Add(item);
        }

        this._steps.Children.Add(this.CreateAddButton(this._items.Count));
        this.Changed?.Invoke();
    }

    private Button CreateAddButton(int index)
    {
        var button = new Button { Classes = { "command" }, HorizontalAlignment = HorizontalAlignment.Left };
        InterfaceIcon.SetButtonLabel(button, "Add", "Add");
        var label = this._items.Count == 0 ? $"Add {this._stepKind} step" :
            index == this._items.Count ? $"Add {this._stepKind} step at the end" :
            $"Add before {this._stepKind} step {index + 1}";
        AutomationProperties.SetName(button, label);
        var hint = this._items.Count == 0 ? $"Add a blank PowerShell {this._stepKind} step." :
            index == this._items.Count ? $"Add a blank PowerShell {this._stepKind} step at the end." :
            $"Insert a blank PowerShell step before {this._stepKind} step {index + 1}.";
        DesktopApp.SetCommandHint(button, hint);
        button.Click += (_, _) => this.Execute(StepEditorActionId.Add, index);
        return button;
    }

    private void Execute(StepEditorActionId action, int index)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        Action execute = action switch
        {
            StepEditorActionId.Add => () => this.Add(index),
            StepEditorActionId.MoveUp => () => this.Move(index, index - 1),
            StepEditorActionId.MoveDown => () => this.Move(index, index + 1),
            StepEditorActionId.Duplicate => () =>
            {
                this._items.Insert(index + 1, this._items[index].Duplicate(this._defaultDirectory));
                this.Rebuild();
            },
            StepEditorActionId.Remove => () =>
            {
                this._items.RemoveAt(index);
                this.Rebuild();
            }
        };
        execute();
    }

    private void Move(int from, int to)
    {
        (this._items[from], this._items[to]) = (this._items[to], this._items[from]);
        this.Rebuild();
    }

    private static Button CreateCommand(string icon, string label, string hint, RotateTransform? rotation = null)
    {
        var glyph = InterfaceIcon.Create(icon);
        glyph.RenderTransform = rotation;
        glyph.RenderTransformOrigin = RelativePoint.Center;
        var button = new Button { Classes = { "command" }, Content = glyph };
        AutomationProperties.SetName(button, label);
        DesktopApp.SetCommandHint(button, hint);
        return button;
    }

    private sealed class StepFields : StackPanel
    {
        private const double StepIdWidth = 280;
        private const double MultilineFieldMinHeight = 72;
        private const double MetadataColumnGap = 24;

        private static readonly FontFamily ScriptFont = new("Consolas, Courier New, monospace");

        private readonly Preparation _original;
        private readonly StackPanel _body = new() { Spacing = EditFormSpacing.LabelSpacing };

        private readonly TextBlock _header = new()
        {
            FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        };

        private readonly Expander _expander;
        private readonly TextBox _name;
        private readonly TextBox _id;
        private readonly TextBox _script;
        private readonly TextBox _directory;
        private readonly TextBox _environment;
        private readonly CheckBox _enabled;
        private readonly CheckBox _inheritElevation;
        private readonly ComboBox _mode;
        private readonly TextBox _lockKeys;
        private readonly ComboBox _condition;
        private readonly FieldFeedback _nameFeedback;
        private readonly FieldFeedback _lockKeysFeedback;
        private readonly FieldFeedback _scriptFeedback;
        private readonly FieldFeedback _environmentFeedback;
        private int _position;

        internal StepFields(Preparation step)
        {
            this._original = step;
            this.Spacing = EditFormSpacing.LabelSpacing;
            this._enabled = new() { Content = "Enabled", IsChecked = step.Enabled };
            var nameFields = new StackPanel { Spacing = EditFormSpacing.LabelSpacing };
            this._name = this.Field(
                "Step name",
                step.Name,
                "Label shown for this step in the editor and output picker.",
                required: true,
                container: nameFields
            );
            var enabled = FieldLabel.WithHelp(
                this._enabled,
                "Run this step when its run condition is met. Turn it off to skip the step while keeping its script and settings."
            );
            enabled.VerticalAlignment = VerticalAlignment.Bottom;
            enabled.Margin = new Thickness(MetadataColumnGap, 0, 0, 0);
            Grid.SetColumn(enabled, 1);
            this._body.Children.Add(
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { nameFields, enabled } }
            );
            this._id = new TextBox { Text = step.Id, Width = StepIdWidth };
            this._id.TextChanged += (_, _) => this.Changed?.Invoke();
            this._mode = new()
            {
                ItemsSource = Enum.GetValues<PreparationMode>(),
                SelectedItem = step.Mode,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            this._condition = new()
            {
                ItemsSource = new[] { "On success", "On failure", "Always" }, SelectedIndex = (int)step.RunCondition
            };
            this._condition.SelectionChanged += (_, _) => this.Changed?.Invoke();
            this._inheritElevation = new() { Content = ElevationFieldText.Label, IsChecked = step.InheritElevation };
            var inheritElevation = FieldLabel.WithHelp(this._inheritElevation, ElevationFieldText.Hint);
            inheritElevation.VerticalAlignment = VerticalAlignment.Bottom;
            inheritElevation.Margin = new Thickness(0, 0, 0, EditFormSpacing.LabelSpacing);
            this._body.Children.Add(
                new WrapPanel
                {
                    Margin = EditFormSpacing.BeforeField,
                    Children =
                    {
                        new StackPanel
                        {
                            Spacing = EditFormSpacing.LabelSpacing,
                            Margin = new Thickness(0, 0, MetadataColumnGap, EditFormSpacing.LabelSpacing),
                            Children =
                            {
                                new FieldLabel(
                                    this._id,
                                    "Step ID",
                                    "An ID unique among the steps in this definition.",
                                    required: true
                                ),
                                this._id
                            }
                        },
                        new StackPanel
                        {
                            Spacing = EditFormSpacing.LabelSpacing,
                            Margin = new Thickness(0, 0, MetadataColumnGap, EditFormSpacing.LabelSpacing),
                            Children =
                            {
                                new FieldLabel(
                                    this._mode,
                                    "Execution mode",
                                    """
                                    Wait: Wait for the script to finish before continuing.
                                    Detached: Start the script and continue without waiting for it to finish.
                                    """
                                ),
                                this._mode
                            }
                        },
                        new StackPanel
                        {
                            Spacing = EditFormSpacing.LabelSpacing,
                            Margin = new Thickness(0, 0, MetadataColumnGap, EditFormSpacing.LabelSpacing),
                            Children =
                            {
                                new FieldLabel(
                                    this._condition,
                                    "Run condition",
                                    """
                                    On success: Run when the preceding work succeeded.
                                    On failure: Run when the preceding work failed.
                                    Always: Run regardless of the preceding result.
                                    """
                                ),
                                this._condition
                            }
                        },
                        inheritElevation
                    }
                }
            );
            this._lockKeys = this.Field(
                "Lock keys",
                step.LockKeys,
                "Wait-mode steps in the same top-level group run one at a time when they share a key. Ungrouped items share their own scope. The step holds its keys until it finishes. " +
                CatalogValidation.InvalidLockKeys,
                required: false
            );
            this._lockKeys.IsEnabled = step.Mode == PreparationMode.Wait;
            this._lockKeysFeedback = new(
                this._body,
                this._lockKeys,
                () => CatalogValidation.AreValidLockKeys(this._lockKeys.Text) ? null : CatalogValidation.InvalidLockKeys,
                this.OnFieldChanged
            );
            this._script = this.Field(
                "PowerShell script",
                step.Script,
                "Enter the PowerShell commands for this step. In Wait mode, a nonzero exit code marks the step as failed.",
                required: true,
                multiline: true
            );
            this._script.FontFamily = ScriptFont;
            this._environment = this.Field(
                "Environment overrides",
                EnvironmentFields.Format(step.Environment),
                "Set variables for this script, one NAME=value per line. A value here overrides the inherited value. Use NAME= to pass an empty value.",
                required: false,
                multiline: true
            );
            this._directory = this.Field(
                "Working directory",
                step.WorkingDirectory,
                "Relative paths in the script resolve from this folder.",
                required: false
            );
            this._body.Children.Add(
                PathPicker.Browse(
                    this._directory,
                    "Browse for working directory",
                    folder: true,
                    "Select the working directory where relative paths resolve."
                )
            );
            this._nameFeedback = new(
                nameFields,
                this._name,
                () => string.IsNullOrWhiteSpace(this._name.Text) ? "Enter a step name." : null,
                this.OnFieldChanged
            );
            this._scriptFeedback = new(
                this._body,
                this._script,
                () => string.IsNullOrWhiteSpace(this._script.Text) ? "Enter a PowerShell script." : null,
                this.OnFieldChanged
            );
            this._directory.TextChanged += (_, _) => this.Changed?.Invoke();
            this._environmentFeedback = new(
                this._body,
                this._environment,
                () => EnvironmentFields.TryRead(this._environment.Text, this._original.Environment, out _)
                    ? null
                    : EnvironmentFields.InvalidOverride,
                this.OnFieldChanged
            );
            this._enabled.IsCheckedChanged += (_, _) => this.Changed?.Invoke();
            this._inheritElevation.IsCheckedChanged += (_, _) => this.Changed?.Invoke();
            this._mode.SelectionChanged += (_, _) =>
            {
                this._lockKeys.IsEnabled = this._mode.SelectedItem is PreparationMode.Wait;
                this.Changed?.Invoke();
            };
            this._expander = new Expander
            {
                Header = this._header,
                Content = this._body,
                IsExpanded = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            this.Children.Add(this._expander);
            this.Children.Add(this.Commands);
        }

        internal Action? Changed { get; set; }

        internal bool HasVisitedErrors
            => this._nameFeedback.HasError || this._lockKeysFeedback.HasError || this._scriptFeedback.HasError ||
               this._environmentFeedback.HasError;

        internal ActionStrip Commands { get; } = new();

        internal void FocusName() => this._name.Focus();

        internal void SetPosition(int position)
        {
            this._position = position;
            this.RefreshHeader();
        }

        internal StepFields Duplicate(string? defaultDirectory)
        {
            var result = new StepFields(this._original with { Id = Guid.NewGuid().ToString("N") });
            result._name.Text = this._name.Text;
            result._script.Text = this._script.Text;
            result._directory.Text = string.IsNullOrWhiteSpace(this._directory.Text) ? defaultDirectory : this._directory.Text;
            result._environment.Text = this._environment.Text;
            result._lockKeys.Text = this._lockKeys.Text;
            result._enabled.IsChecked = this._enabled.IsChecked;
            result._inheritElevation.IsChecked = this._inheritElevation.IsChecked;
            result._mode.SelectedItem = this._mode.SelectedItem;
            result._condition.SelectedIndex = this._condition.SelectedIndex;
            return result;
        }

        internal Preparation Read()
        {
            if (!EnvironmentFields.TryRead(this._environment.Text, this._original.Environment, out var environment))
            {
                throw new ArgumentException(EnvironmentFields.InvalidOverride);
            }

            return this._original with
            {
                Id = this._id.Text?.Trim() ?? "",
                Name = this._name.Text?.Trim() ?? "",
                Script = this._script.Text ?? "",
                Enabled = this._enabled.IsChecked == true,
                InheritElevation = this._inheritElevation.IsChecked == true,
                WorkingDirectory = string.IsNullOrWhiteSpace(this._directory.Text) ? null : this._directory.Text.Trim(),
                Environment = environment,
                LockKeys = string.IsNullOrWhiteSpace(this._lockKeys.Text) ? null : this._lockKeys.Text,
                Mode = this._mode.SelectedItem is PreparationMode mode ? mode : PreparationMode.Wait,
                RunCondition = (StepRunCondition)this._condition.SelectedIndex
            };
        }

        private void OnFieldChanged()
        {
            this.RefreshHeader();
            this.Changed?.Invoke();
        }

        private void RefreshHeader()
        {
            var name = string.IsNullOrWhiteSpace(this._name.Text) ? "Unnamed step" : this._name.Text.Trim();
            var error = this.HasVisitedErrors ? " (has errors)" : "";
            this._header.Text = $"{this._position}. {name}{error}";
            AutomationProperties.SetName(this._expander, this._header.Text);
        }

        private TextBox Field(
            string label,
            string? value,
            string hint,
            bool required,
            bool multiline = false,
            StackPanel? container = null)
        {
            container ??= this._body;
            var field = new TextBox
            {
                Text = value, AcceptsReturn = multiline, MinHeight = multiline ? MultilineFieldMinHeight : 0
            };
            container.Children.Add(new FieldLabel(field, label, hint, required) { Margin = EditFormSpacing.BeforeField });
            container.Children.Add(field);
            return field;
        }
    }
}