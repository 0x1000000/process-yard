using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Microsoft.Extensions.Logging;
using ProcessYard.App.Workspace;
using ProcessYard.Windows.Startup;

namespace ProcessYard.App.Settings;

internal sealed class SignInStartupPage : WorkspacePage
{
    internal SignInStartupPage(string executable, ILogger<SignInStartupPage>? logger = null)
    {
        var startup = new CheckBox { Content = "Start ProcessYard when I sign in", IsEnabled = false };
        var elevate = new CheckBox { Content = "Run as administrator", IsEnabled = false };
        var status = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var apply = new Button { Content = "Apply", IsEnabled = false };
        var currentState = SignInStartupStates.Unavailable;
        var isElevated = SignInStartup.IsProcessElevated();
        var elevationHint = new TextBlock
        {
            Text = SignInStartup.AdministratorRequiredMessage, TextWrapping = TextWrapping.Wrap, IsVisible = !isElevated
        };
        var replacementHint = new TextBlock
        {
            Text
                = "Someone with write access could replace this executable. If administrator startup is enabled, Windows would run the replacement as administrator when you sign in.",
            TextWrapping = TextWrapping.Wrap,
            IsVisible = !SignInStartup.IsInstallationProtected(executable)
        };
        var busy = false;
        DesktopApp.SetCommandHint(elevate, !isElevated ? SignInStartup.AdministratorRequiredMessage : null);

        var content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                FieldLabel.WithHelp(startup, "Open ProcessYard automatically when you sign in to Windows."),
                new StackPanel
                {
                    Margin = new Thickness(28, 0, 0, 0),
                    Spacing = 4,
                    Children =
                    {
                        FieldLabel.WithHelp(
                            elevate,
                            "Start ProcessYard with administrator privileges at sign-in."
                        ),
                        elevationHint,
                        replacementHint
                    }
                },
                new ActionStrip { Children = { apply } },
                status
            }
        };

        this.BuildPage("Windows sign-in", new ScrollViewer { Content = FormCard(content) });
        this.AttachedToVisualTree += async (_, _) => await UpdateAsync(() => SignInStartup.InspectAsync(executable));
        startup.IsCheckedChanged += (_, _) => UpdateControls();
        elevate.IsCheckedChanged += (_, _) => UpdateControls();
        apply.Click += async (_, _) =>
        {
            var enabled = startup.IsChecked == true;
            await UpdateAsync(
                () => SignInStartup.ApplyAsync(
                    enabled,
                    enabled && elevate.IsChecked == true,
                    executable,
                    currentState == SignInStartupStates.EnabledWithElevation
                ),
                applying: true
            );
        };

        async Task UpdateAsync(Func<Task<SignInStartupStatus>> action, bool applying = false)
        {
            if (busy)
            {
                return;
            }

            busy = true;
            UpdateControls();
            var result = await action();
            var failed = result.State == SignInStartupStates.Unavailable;
            if (applying)
            {
                logger?.Log(
                    failed ? LogLevel.Error : LogLevel.Information,
                    "Windows sign-in configuration result {State}",
                    result.State
                );
            }
            else if (failed)
            {
                logger?.LogWarning("Windows sign-in configuration could not be inspected");
            }

            if (!failed)
            {
                currentState = result.State;
            }

            startup.IsChecked = currentState is not (SignInStartupStates.Disabled or SignInStartupStates.Unavailable);
            elevate.IsChecked = currentState is SignInStartupStates.EnabledWithElevation or SignInStartupStates.PendingElevation;
            status.Classes.Set("failed", failed);
            status.Text = result.State switch
            {
                SignInStartupStates.PendingElevation => "Select Apply to update the existing administrator startup entry.",
                SignInStartupStates.Moved =>
                    "The startup entry points to another installation. Clear the startup checkbox and apply to remove it.",
                SignInStartupStates.Unavailable => result.Detail ?? "Windows sign-in settings are unavailable.",
                _ => null
            };
            status.IsVisible = status.Text is not null;
            busy = false;
            UpdateControls();
        }

        void UpdateControls()
        {
            var canEdit = !busy && currentState != SignInStartupStates.Unavailable;
            var enabled = startup.IsChecked == true;
            var wasEnabled = currentState != SignInStartupStates.Disabled;
            var wasElevated = currentState == SignInStartupStates.EnabledWithElevation;
            var adminStartupSaved = wasElevated || currentState == SignInStartupStates.PendingElevation;
            var needsAdministrator = !isElevated && adminStartupSaved;
            startup.IsEnabled = canEdit && !needsAdministrator;
            elevate.IsEnabled = canEdit && isElevated && enabled && currentState != SignInStartupStates.Moved;
            apply.IsEnabled = canEdit && !needsAdministrator && (enabled != wasEnabled || enabled &&
                currentState != SignInStartupStates.Moved && (currentState == SignInStartupStates.PendingElevation ||
                                                              (elevate.IsChecked == true) != wasElevated));
            DesktopApp.SetCommandHint(apply, needsAdministrator ? SignInStartup.AdministratorRequiredMessage : null);
        }
    }
}