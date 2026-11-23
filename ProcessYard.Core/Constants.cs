namespace ProcessYard.Core;

public static class EnvironmentVariableNames
{
    public const string OutputEncoding = "PROCESSYARD_OUTPUT_ENCODING";
}

public static class ProfileFileNames
{
    public const string Catalog = "managed-apps.json";
    public const string ManagerSettings = "settings.json";
    public const string DesktopPreferences = "desktop.json";
}

public static class DesktopThemeNames
{
    public const string System = "System";
    public const string Light = "Light";
    public const string WarmLight = "Warm Light";
    public const string Dark = "Dark";
}

public static class DesktopLayoutLimits
{
    public const double MinWindowWidth = 900;
    public const double MinWindowHeight = 600;
    public const double MinNavigationWidth = 240;
    public const double MaxNavigationWidth = 700;
}

public static class OutputReadLimits
{
    public const int MinLines = 1;
    public const int MaxStepLines = 5000;
    public const int MaxLogLines = 5000;
    public const int DefaultStepLines = 500;
}
