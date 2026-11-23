using Avalonia.Controls;
using ProcessYard.App.Workspace;

namespace ProcessYard.App.Editors;

internal static class PathPicker
{
    internal static Button Browse(TextBox field, string title, bool folder, string? newFileName = null, string? label = null)
    {
        var button = new Button { Classes = { "command" } };
        InterfaceIcon.SetButtonLabel(button, "Folder", label ?? title);
        DesktopApp.SetCommandHint(button, $"Open the picker to {title.ToLowerInvariant()}.");
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(field) is Window { Content: DesktopShell shell } &&
                await PickAsync(shell, field.Text, title, folder, newFileName) is { } path)
            {
                field.Text = path;
            }
        };
        return button;
    }

    private static async Task<string?> PickAsync(
        DesktopShell shell,
        string? currentValue,
        string title,
        bool folder,
        string? newFileName)
    {
        var location = new TextBox { PlaceholderText = "Enter an absolute path", Text = currentValue };
        var entries = new ListBox { Height = 220 };
        var openFolder = new Button { Content = "Open folder" };
        var parent = new Button { Content = "Parent folder" };
        DesktopApp.SetCommandHint(openFolder, "Show the contents of the selected folder.");
        DesktopApp.SetCommandHint(parent, "Show the parent of the current folder.");
        var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new FieldLabel(location, "Path", "Enter an absolute path or select an item below.", required: true),
                location,
                new ActionStrip { Children = { openFolder, parent } },
                new FieldLabel(entries, "Folder contents", "Select an item to fill in its path."),
                entries,
                status
            }
        };
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (AbsolutePath(currentValue) is { } initial)
        {
            directory = Directory.Exists(initial) ? initial : Path.GetDirectoryName(initial) ?? directory;
        }

        if (string.IsNullOrWhiteSpace(location.Text))
        {
            location.Text = newFileName is null ? directory : Path.Combine(directory, newFileName);
        }

        string? result = null;

        bool Accept()
        {
            var path = AbsolutePath(location.Text);
            if (path is not null && newFileName is not null && !Path.HasExtension(path))
            {
                path += Path.GetExtension(newFileName);
            }

            if (path is null || (folder ? !Directory.Exists(path) :
                    newFileName is null ? !File.Exists(path) :
                    Directory.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path))))
            {
                status.Text = folder ? "Choose an existing folder." :
                    newFileName is null ? "Choose an existing file." : "Enter a file path in an existing folder.";
                return false;
            }

            result = path;
            return true;
        }

        entries.SelectionChanged += (_, _) =>
        {
            if (entries.SelectedItem is string entry)
            {
                location.Text = entry;
            }
        };
        openFolder.Click += async (_, _) =>
        {
            if (AbsolutePath(location.Text) is { } requested && Directory.Exists(requested))
            {
                await LoadAsync(requested, updateLocation: true);
            }
            else
            {
                status.Text = "Enter or select a folder to open.";
            }
        };
        parent.Click += async (_, _) =>
        {
            if (Path.GetDirectoryName(directory) is { } parentDirectory)
            {
                await LoadAsync(parentDirectory, updateLocation: true);
            }
        };

        var prompt = shell.ShowPromptAsync(title, body, "Select", Accept, actionHint: "Use the selected path in the editor.");
        if (!prompt.IsCompleted)
        {
            await LoadAsync(directory, updateLocation: false);
        }

        return await prompt ? result : null;

        async Task LoadAsync(string path, bool updateLocation)
        {
            openFolder.IsEnabled = parent.IsEnabled = false;
            DesktopApp.SetCommandHint(openFolder, "Folder contents are loading.");
            DesktopApp.SetCommandHint(parent, "Folder contents are loading.");
            status.Text = "";
            try
            {
                var contents = await Task.Run(()
                    => (folder ? Directory.EnumerateDirectories(path) : Directory.EnumerateFileSystemEntries(path))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                );
                directory = path;
                entries.ItemsSource = contents;
                if (updateLocation)
                {
                    location.Text = newFileName is null ? directory : Path.Combine(directory, newFileName);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                status.Text = exception.Message;
            }
            finally
            {
                openFolder.IsEnabled = true;
                parent.IsEnabled = Path.GetDirectoryName(directory) is not null;
                DesktopApp.SetCommandHint(openFolder, "Show the contents of the selected folder.");
                DesktopApp.SetCommandHint(
                    parent,
                    parent.IsEnabled ? "Show the parent of the current folder." : "The current folder is already at the root."
                );
            }
        }
    }

    private static string? AbsolutePath(string? text)
    {
        var path = text?.Trim();
        return path is not null && Path.IsPathFullyQualified(path) ? path : null;
    }
}
