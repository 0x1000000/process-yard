using Avalonia.Controls;
using ProcessYard.App.Actions.Enums;
using ProcessYard.App.Settings;

namespace ProcessYard.App.Workspace;

internal sealed class WorkspaceNavigation
{
    private readonly SettingsPageFactory _settings;
    private bool _confirmingDeparture;

    internal WorkspaceNavigation(DesktopShell shell, SettingsPageFactory settings, Func<WorkspaceActionId, Task> execute)
    {
        this.Shell = shell;
        this._settings = settings;
        shell.AppsButton.Click += async (_, _) => await execute(WorkspaceActionId.OpenApplications);
        shell.SettingsButton.Click += async (_, _) => await execute(WorkspaceActionId.OpenSettings);
        shell.AboutButton.Click += async (_, _) => await execute(WorkspaceActionId.OpenAbout);
    }

    internal DesktopShell Shell { get; }

    internal Control? Dashboard { get; private set; }

    internal async Task OpenAppsAsync()
    {
        if (this.Shell.Page is WorkspacePage && await this.CanLeavePageAsync())
        {
            this.ShowDashboard();
        }
    }

    internal async Task OpenUtilityAsync<TPage>(Func<TPage> create) where TPage : WorkspacePage
    {
        if (this.Shell.Page is TPage || !await this.CanLeavePageAsync())
        {
            return;
        }

        var fromSettings = this.Shell.Page is SettingsPage;
        this.ShowPage(create(), settings: fromSettings, returnTo: fromSettings ? OpenSettingsAsync : null);
    }

    internal async Task OpenAboutAsync()
    {
        if (this.Shell.Page is not AboutPage && await this.CanLeavePageAsync())
        {
            this.ShowPage(new AboutPage());
        }
    }

    internal async Task OpenSettingsAsync()
    {
        if (this.Shell.Page is SettingsPage || !await this.CanLeavePageAsync())
        {
            return;
        }

        var previous = this.Shell.Page;
        var (current, error) = await this._settings.LoadAsync();

        if (ReferenceEquals(previous, this.Shell.Page))
        {
            this.ShowPage(this._settings.Create(current, error, this), settings: true);
        }
    }

    internal void SetDashboard(Control dashboard)
    {
        var shell = this.Shell;

        if (ReferenceEquals(shell.Page, this.Dashboard) && shell.Page is not WorkspacePage)
        {
            shell.Page = dashboard;
        }

        this.Dashboard = dashboard;
    }

    internal void ShowPage(WorkspacePage page, bool settings = false, Func<Task>? returnTo = null)
    {
        var shell = this.Shell;
        shell.Page = page;
        shell.UpdateNavigationSelection(settings);
        page.Completed += async saved =>
        {
            if (ReferenceEquals(shell.Page, page) && (saved || await this.CanLeavePageAsync()))
            {
                if (returnTo is null)
                {
                    this.ShowDashboard();
                }
                else
                {
                    await returnTo();
                }
            }
        };
    }

    internal async Task<bool> CanLeavePageAsync(Action? activate = null)
    {
        if (this.Shell.HasPrompt)
        {
            return false;
        }

        if (this.Shell.Page is not WorkspacePage page)
        {
            return true;
        }

        if (page.IsSaving || this._confirmingDeparture)
        {
            return false;
        }

        if (!page.HasChanges)
        {
            return true;
        }

        this._confirmingDeparture = true;

        try
        {
            activate?.Invoke();
            return await this.Shell.ShowPromptAsync(
                "Discard changes",
                DesktopApp.Text("Leave this page and discard your unsaved changes?"),
                "Discard",
                actionHint: "Leave this page and discard your unsaved changes."
            );
        }
        finally
        {
            this._confirmingDeparture = false;
        }
    }

    private void ShowDashboard()
    {
        this.Shell.Page = this.Dashboard;
        this.Shell.UpdateNavigationSelection(false);
    }
}