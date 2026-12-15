using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProcessYard.Core;

public sealed record Catalog(ImmutableArray<Group> Groups, ImmutableArray<Entry> Applications)
{
    public static Catalog Empty { get; } = new([], []);
}

public sealed record Placement(
    string? GroupId = null,
    bool IncludeInFolderActions = true,
    bool AllowParallelStart = false,
    bool DisregardGroupSteps = false);

public sealed record Group(
    string Id,
    string Name,
    Placement? GroupBehavior,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<Preparation> PreparationSteps)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(GroupEnvironmentJsonConverter))]
    public ImmutableDictionary<string, string>? Environment { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoStart { get; init; }
}

public sealed record Entry(
    string Id,
    string? Name,
    string? TargetId,
    Placement? GroupBehavior,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<Preparation> PreparationSteps,
    string? Description = null,
    string? Url = null,
    bool RunApplication = true,
    Launch? LaunchStep = null,
    bool WatchLog = false,
    LogWatch? LogWatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<Preparation> CleanupSteps = default)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoStart { get; init; }
}

public sealed record Preparation(
    string Id,
    string Name,
    string Script,
    bool Enabled = true,
    string? WorkingDirectory = null,
    ImmutableDictionary<string, string>? Environment = null,
    PreparationMode Mode = PreparationMode.Wait,
    string ScriptType = Preparation.PowerShellScriptType,
    StepRunCondition RunCondition = StepRunCondition.OnSuccess)
{
    internal const string PowerShellScriptType = "ps";
    internal const char LockKeySeparator = ',';

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockKeys { get; init; }

    public bool InheritElevation { get; init; }

    internal bool ShouldRun(bool previousSucceeded) => this.Enabled && (this.RunCondition switch
    {
        StepRunCondition.OnSuccess => previousSucceeded,
        StepRunCondition.OnFailure => !previousSucceeded,
        StepRunCondition.Always => true
    });

    internal string[] GetLockKeys() => this.Mode == PreparationMode.Wait && this.LockKeys is { } keys
        ? keys.Split(LockKeySeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
        : [];
}

public enum PreparationMode
{
    Wait,
    Detached
}

public enum MonitoringMode
{
    None,
    StartupReadiness,
    ContinuousProcessing
}

public enum OutputStream
{
    Stdout,
    Stderr,
    Manager
}

public enum MarkerStream
{
    Both,
    Stdout,
    Stderr
}

public enum ShutdownMode
{
    CtrlBreak,
    CloseWindow,
    SendStdinLine
}

public sealed record Marker(string Text, MarkerStream Stream = MarkerStream.Both);

public sealed record Launch(
    string Id,
    string Name,
    string? Executable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<string> Arguments,
    string? WorkingDirectory = null,
    ImmutableDictionary<string, string>? Environment = null,
    ShutdownMode Shutdown = ShutdownMode.CtrlBreak,
    MonitoringMode? Monitoring = null,
    Marker? StartupKeyword = null,
    int? StartupTimeoutSeconds = null,
    Marker? Success = null,
    Marker? Error = null,
    Marker? Processing = null)
{
    public bool InheritElevation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableStandardInput { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExitCommand { get; init; }

    [JsonIgnore]
    public MonitoringMode EffectiveMonitoring => this.Monitoring ??
                                                 (this.StartupKeyword is null
                                                     ? MonitoringMode.None
                                                     : MonitoringMode.StartupReadiness);
}

public sealed record LogWatch(
    string Id,
    string Folder,
    string Mask,
    int PollingSeconds = 10,
    int RetainedLines = 500,
    bool Primary = false);

public sealed record ManagerSettings(
    bool AutomationEnabled = true,
    string Binding = ManagerSettings.DefaultBinding,
    string? Token = null,
    int RetainedLines = 2000,
    int RetainedCharacters = 250000,
    string? DefinitionPath = null,
    InternalLoggingSettings? InternalLogging = null,
    int PreparationLockTimeoutTenths = Preferences.PreparationLockTimeout.DefaultTenths)
{
    public const string DefaultBinding = "http://127.0.0.1:5189";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true,
    RespectRequiredConstructorParameters = false
)]
[JsonSerializable(typeof(Catalog))]
[JsonSerializable(typeof(Entry))]
[JsonSerializable(typeof(Group))]
[JsonSerializable(typeof(ManagerSettings))]
[JsonSerializable(typeof(OutputPage))]
public partial class ProcessYardJson : JsonSerializerContext;