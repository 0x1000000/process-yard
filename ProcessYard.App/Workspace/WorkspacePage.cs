using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;

namespace ProcessYard.App.Workspace;

internal abstract class WorkspacePage : UserControl
{
    private Func<bool>? _hasChanges;

    internal bool IsSaving { get; private protected set; }

    internal bool HasChanges => this._hasChanges?.Invoke() == true;

    internal event Action<bool>? Completed;

    protected void BuildPage(string title, Control body, Button? save = null, Control? status = null, bool isRootPage = false)
    {
        var actions = new ActionStrip();
        if (save is not null)
        {
            if (!isRootPage)
            {
                var cancel = new Button { Classes = { "command" } };
                InterfaceIcon.SetButtonLabel(cancel, "Cancel", "Cancel");
                DesktopApp.SetCommandHint(
                    cancel,
                    $"Leave {title} and return to the previous page (Esc). If you have unsaved edits, you'll be asked before they're discarded."
                );
                cancel.Click += (_, _) => this.Finish(false);
                actions.Children.Add(cancel);
            }

            save.Classes.Add("accent");
            InterfaceIcon.SetButtonLabel(save, "Save", "Save", onAccent: true);
            var saveHint = isRootPage
                ? $"Save changes in {title} (Enter)."
                : $"Save changes in {title} and return to the previous page (Enter).";
            DesktopApp.SetCommandHint(save, saveHint);
            save.PropertyChanged += (_, args) =>
            {
                if (args.Property == IsEnabledProperty)
                {
                    DesktopApp.SetCommandHint(save, save.IsEnabled ? saveHint : "Saving changes.");
                }
            };
            actions.Children.Add(save);
        }

        var heading = new TextBlock
        {
            Text = title,
            Classes = { "page-title" },
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
        };
        var header = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Children = { heading, actions } };
        if (!isRootPage)
        {
            var back = new Button
            {
                Content = InterfaceIcon.Create("ArrowLeft"),
                Classes = { "page-back" },
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Avalonia.Automation.AutomationProperties.SetName(back, "Back");
            DesktopApp.SetCommandHint(
                back,
                $"Return to the previous page from {title} (Esc). If you have unsaved edits, you'll be asked before they're discarded."
            );
            back.Click += (_, _) => this.Finish(false);
            header.Children.Add(back);
        }

        Grid.SetColumn(heading, 1);
        Grid.SetColumn(actions, 2);
        body.MaxWidth = Math.Min(body.MaxWidth, 1050);
        body.Margin = new Thickness(24, 16, 24, 24);
        var page = new Grid { RowDefinitions = new("Auto,*,Auto") };
        page.Children.Add(new Border { Child = header, Classes = { "page-header" } });
        Grid.SetRow(body, 1);
        page.Children.Add(body);
        if (status is not null)
        {
            status.Margin = new Thickness(24, 0, 24, 16);
            Grid.SetRow(status, 2);
            page.Children.Add(status);
        }

        this.Content = page;
        this.KeyDown += (_, args) =>
        {
            if (!isRootPage && args.Key == Key.Escape)
            {
                args.Handled = true;
                this.Finish(false);
            }
        };
    }

    protected void TrackChanges(params Control[] sections) => this.TrackChanges(null, sections);

    // Capture the baseline when Save is clicked and adopt it only after persistence succeeds.
    protected Func<Action> TrackChanges(Action? changed, params Control[] sections)
    {
        var original = Capture();
        this._hasChanges = () => !Capture().SequenceEqual(original);
        if (changed is not null)
        {
            foreach (var control in Controls())
            {
                control.PropertyChanged += (_, args) =>
                {
                    if (args.Property == TextBox.TextProperty || args.Property == CheckBox.IsCheckedProperty ||
                        args.Property == ComboBox.SelectedItemProperty)
                    {
                        changed();
                    }
                };
            }
        }

        return () =>
        {
            var submitted = Capture();
            return () =>
            {
                original = submitted;
                changed?.Invoke();
            };
        };

        IEnumerable<Control> Controls()
            => sections.SelectMany(static section => section.GetSelfAndLogicalDescendants())
                .OfType<Control>()
                .Where(static control => control is TextBox or CheckBox or ComboBox);

        (Control, object?)[] Capture()
            => Controls()
                .Select(static control => (control, control switch
                    {
                        TextBox text => (object?)text.Text,
                        CheckBox check => check.IsChecked,
                        ComboBox choice => choice.SelectedItem,
                        _ => null
                    })
                )
                .ToArray();
    }

    protected void Finish(bool saved)
    {
        if (!this.IsSaving)
        {
            this.Completed?.Invoke(saved);
        }
    }

    protected static Border FormCard(Control body) => new() { Child = body, Classes = { "card" } };
}