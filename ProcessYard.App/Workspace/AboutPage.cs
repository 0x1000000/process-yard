using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ProcessYard.App.Workspace;

internal sealed class AboutPage : WorkspacePage
{
    private const string RepositoryUrl = "https://github.com/0x1000000/process-yard";
    private const double MaxCardWidth = 620;

    internal AboutPage()
    {
        var version = typeof(AboutPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                      ?.InformationalVersion ?? throw new InvalidOperationException("The app version is missing.");
        var repositoryLink = new HyperlinkButton
        {
            Content = RepositoryUrl,
            NavigateUri = new Uri(RepositoryUrl),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0)
        };
        DesktopApp.SetCommandHint(repositoryLink, "Open the ProcessYard repository on GitHub.");

        var content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = $"Version {version}", Classes = { "section-title" } },
                new TextBlock
                {
                    Text = "Windows desktop process orchestrator for humans and AI agents. Automate application lifecycles, "
                           + "monitor console output and logs, manage interactive CLI sessions, and let AI agents configure "
                           + "and control processes through MCP.",
                    TextWrapping = TextWrapping.Wrap
                },
                repositoryLink,
                new TextBlock { Text = "MIT License" }
            }
        };
        var card = FormCard(content);
        card.VerticalAlignment = VerticalAlignment.Top;
        var body = new ScrollViewer
        {
            Content = card,
            MaxWidth = MaxCardWidth,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        this.BuildPage("About ProcessYard", body, isRootPage: true);
    }
}
