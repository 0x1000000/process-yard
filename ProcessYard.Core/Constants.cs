namespace ProcessYard.Core;

public static class ProfileFileNames
{
    public const string Catalog = "managed-apps.json";
    public const string ManagerSettings = "settings.json";
}

public static class OutputReadLimits
{
    public const int MinLines = 1;
    public const int MaxStepLines = 5000;
    public const int MaxLogLines = 5000;
    public const int DefaultStepLines = 500;
}