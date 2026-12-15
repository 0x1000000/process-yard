using Avalonia.Controls;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Settings;
using ProcessYard.App.Workspace.Status;

namespace ProcessYard.App.Workspace;

internal sealed class DesktopAppearance
{
    private static readonly string[] ThemeChoices =
        [DesktopThemeNames.System, DesktopThemeNames.Light, DesktopThemeNames.WarmLight, DesktopThemeNames.Dark];

    private static readonly string[] OverviewViewChoices = [OverviewViewModes.Tiles, OverviewViewModes.Grid];
    private readonly Func<DesktopPreferences> _read;
    private readonly Action<DesktopPreferences> _update;
    private readonly StatusBar _statusBar;
    private readonly Dictionary<string, NativeMenuItem> _themeItems = new(StringComparer.Ordinal);

    private readonly NativeMenuItem _notificationOption = new("Lifecycle notifications")
    {
        ToggleType = MenuItemToggleType.CheckBox
    };

    private ComboBox? _themeField;
    private ComboBox? _overviewViewField;
    private CheckBox? _notificationsField;

    internal DesktopAppearance(StatusBar statusBar, Func<DesktopPreferences> read, Action<DesktopPreferences> update)
    {
        this._read = read;
        this._update = update;
        var preferences = read();
        this._statusBar = statusBar;
        statusBar.WireAppearanceButtons(ExecuteAppearanceAction);
        statusBar.SelectViewMode(preferences.OverviewViewMode);
        this._notificationOption.IsChecked = preferences.Notifications;
    }

    private DesktopPreferences Preferences => this._read();

    internal void AddTrayItems(NativeMenu menu, Func<WorkspaceActionId, Task> execute)
    {
        var appearance = new NativeMenuItem("Appearance") { Menu = new NativeMenu() };

        foreach (var theme in ThemeChoices)
        {
            var choice = new NativeMenuItem(theme) { ToggleType = MenuItemToggleType.Radio };
            choice.Click += (_, _) => ExecuteAppearanceAction(AppearanceActionId.SetTheme, theme);
            appearance.Menu.Items.Add(choice);
            this._themeItems.Add(theme, choice);
        }

        this.SynchronizeTheme();
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(appearance);
        this._notificationOption.Click += async (_, _) => await execute(WorkspaceActionId.ToggleLifecycleNotifications);
        menu.Items.Add(this._notificationOption);
    }

    internal StackPanel CreateFields()
    {
        var selection = CreateChoice(ThemeChoices, this.Preferences.Theme, AppearanceActionId.SetTheme);
        var overviewView = CreateChoice(
            OverviewViewChoices,
            this.Preferences.OverviewViewMode,
            AppearanceActionId.SetOverviewViewMode
        );
        this._themeField = selection;
        this._overviewViewField = overviewView;
        var appearanceFields = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Appearance", Classes = { "section-title" } },
                new FieldLabel(selection, "Theme", "Choose the color theme used by ProcessYard."),
                selection,
                new FieldLabel(overviewView, "View", "Choose how applications and groups appear in the overview."),
                overviewView
            }
        };
        this._notificationsField = new CheckBox
        {
            Content = "Show lifecycle notifications", IsChecked = this.Preferences.Notifications
        };
        this._notificationsField.IsCheckedChanged += (_, _) =>
        {
            if ((this._notificationsField.IsChecked == true) != this.Preferences.Notifications)
            {
                this.ToggleNotifications();
            }
        };
        appearanceFields.Children.Add(
            FieldLabel.WithHelp(this._notificationsField, "Show desktop notifications for application lifecycle events.")
        );
        return appearanceFields;
    }

    internal void ToggleNotifications() => this.SetNotifications(!this.Preferences.Notifications);

    private ComboBox CreateChoice(string[] items, string selected, AppearanceActionId action)
    {
        var choice = new ComboBox { ItemsSource = items, SelectedItem = selected };
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedItem is string value)
            {
                this.ExecuteAppearanceAction(action, value);
            }
        };
        return choice;
    }

    private void SetNotifications(bool enabled)
    {
        if (this.Preferences.Notifications == enabled)
        {
            return;
        }

        this._update(this.Preferences with { Notifications = enabled });
        this._notificationOption.IsChecked = enabled;

        if (this._notificationsField is not null)
        {
            this._notificationsField.IsChecked = enabled;
        }
    }

    private void ExecuteAppearanceAction(AppearanceActionId action, string value)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        Action<string> apply = action switch
        {
            AppearanceActionId.SetTheme => SetTheme,
            AppearanceActionId.SetOverviewViewMode => SetOverviewViewMode
        };
        apply(value);
    }

    private void SetTheme(string theme)
    {
        if (this.Preferences.Theme == theme)
        {
            return;
        }

        this._update(this.Preferences with { Theme = theme });
        SynchronizeTheme();

        if (this._themeField is not null)
        {
            this._themeField.SelectedItem = theme;
        }
    }

    private void SynchronizeTheme()
    {
        this._statusBar.SelectTheme(this.Preferences.Theme);

        foreach (var (name, item) in this._themeItems)
        {
            item.IsChecked = name == this.Preferences.Theme;
        }
    }

    private void SetOverviewViewMode(string mode)
    {
        if (this.Preferences.OverviewViewMode == mode)
        {
            return;
        }

        this._update(this.Preferences with { OverviewViewMode = mode });
        this._statusBar.SelectViewMode(mode);

        if (this._overviewViewField is not null)
        {
            this._overviewViewField.SelectedItem = mode;
        }
    }
}