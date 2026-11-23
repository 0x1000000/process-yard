namespace ProcessYard.TestWindow;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is not [var closeMode, var readyFile, var closeFile] || closeMode is not ("accept" or "refuse"))
        {
            return 2;
        }

        Application.EnableVisualStyles();
        using var window = new Form { Text = $"ProcessYard test window {Environment.ProcessId}" };
        window.Shown += (_, _) => File.WriteAllText(readyFile, Environment.ProcessId.ToString());
        window.FormClosing += (_, eventArgs) =>
        {
            File.WriteAllText(closeFile, "close requested");
            eventArgs.Cancel = closeMode == "refuse";
        };
        Application.Run(window);
        return 0;
    }
}