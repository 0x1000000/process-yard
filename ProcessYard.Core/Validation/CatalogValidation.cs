using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ProcessYard.Core.Validation;

public static partial class CatalogValidation
{
    internal const string InvalidLockKeys = "Use comma-separated identifiers such as database, _cache2.";
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;

    public static void Validate(Catalog catalog, bool allowQualifiedIds = false, bool allowSourcePaths = false)
    {
        var errors = new List<ValidationError>();
        if (catalog.Groups.IsDefault || catalog.Applications.IsDefault)
        {
            throw new CatalogValidationException([new("catalog", "Both ordered collections are required.")]);
        }

        var groups = Index(catalog.Groups, static group => group.Id, "groups");
        var entries = Index(catalog.Applications, static entry => entry.Id, "applications");
        var names = new HashSet<string>(IdComparer);

        foreach (var group in catalog.Groups)
        {
            if (group is null)
            {
                continue;
            }

            var field = $"groups[{group.Id}]";
            if (string.IsNullOrWhiteSpace(group.Name) || !names.Add(group.Name.Trim()))
            {
                Error(field + ".name", "Supply a unique group name.");
            }

            CheckPlacement(group.GroupBehavior, field);
            var ancestors = new HashSet<string>(IdComparer) { group.Id ?? "" };
            var parent = group.GroupBehavior?.GroupId;
            while (parent is not null && groups.TryGetValue(parent, out var ancestor))
            {
                if (!ancestors.Add(parent))
                {
                    Error(field + ".groupBehavior.groupId", "Group hierarchy contains a cycle.");
                    break;
                }

                parent = ancestor.GroupBehavior?.GroupId;
            }

            CheckSteps(group.PreparationSteps, null, [], field);
            if (group.Environment is { } environment)
            {
                var variables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in environment)
                {
                    if (string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0') || value is null ||
                        value.Contains('\0') || !variables.Add(name))
                    {
                        Error(field + ".environment", "Supply unique, valid environment variable names and string values.");
                        break;
                    }
                }
            }
        }

        foreach (var entry in catalog.Applications)
        {
            if (entry is null)
            {
                continue;
            }

            var field = $"applications[{entry.Id}]";
            CheckPlacement(entry.GroupBehavior, field);
            if (entry.TargetId is { } target)
            {
                if (entry.AutoStart)
                {
                    Error(field + ".autoStart", "Links cannot start automatically on their own.");
                }

                if (!entries.TryGetValue(target, out var targetEntry) || targetEntry.TargetId is not null)
                {
                    Error(field + ".targetId", "Target must be an existing application.");
                }

                if (!entry.CleanupSteps.IsDefaultOrEmpty)
                {
                    Error(field + ".cleanupSteps", "Define cleanup steps on the target application.");
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                Error(field + ".name", "Name is required.");
            }

            if (!string.IsNullOrEmpty(entry.Url) && (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var url) ||
                                                     (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
                                                     string.IsNullOrEmpty(url.Host)))
            {
                Error(field + ".url", "An absolute HTTP or HTTPS URL is required.");
            }

            CheckSteps(entry.PreparationSteps, entry.RunApplication ? entry.LaunchStep : null, entry.CleanupSteps, field);
            if (entry.RunApplication)
            {
                if (entry.LaunchStep is { } launch)
                {
                    CheckLaunch(launch, field + ".launchStep");
                }
                else
                {
                    Error(field + ".launchStep", "A supervised launch requires a launch step.");
                }
            }
            else if (entry.PreparationSteps.IsDefaultOrEmpty || !entry.PreparationSteps.Any(static step => step?.Enabled == true))
            {
                Error(field + ".preparationSteps", "Enable at least one local step.");
            }

            if (entry.WatchLog)
            {
                CheckWatch(entry.LogWatch, field + ".logWatch");
            }
        }

        if (errors.Count != 0)
        {
            throw new CatalogValidationException(errors);
        }

        void Error(string field, string message) => errors.Add(new(field, message));

        Dictionary<string, T> Index<T>(ImmutableArray<T> items, Func<T, string> id, string field)
        {
            var index = new Dictionary<string, T>(IdComparer);
            for (var position = 0; position < items.Length; position++)
            {
                var key = items[position] is { } item ? id(item) : null;
                if (key is null || !(allowQualifiedIds ? IsValidCatalogId(key) : IsValidId(key)) ||
                    !index.TryAdd(key, items[position]))
                {
                    Error($"{field}[{position}].id", "Supply a unique ASCII ID.");
                }
            }

            return index;
        }

        void CheckPlacement(Placement? placement, string field)
        {
            if (placement?.GroupId is { } parent && !groups.ContainsKey(parent))
            {
                Error(field + ".groupBehavior.groupId", "Parent group does not exist.");
            }
        }

        void CheckSteps(ImmutableArray<Preparation> steps, Launch? launch, ImmutableArray<Preparation> cleanup, string field)
        {
            var ids = new HashSet<string>(IdComparer);
            CheckScripts(steps, "preparationSteps");
            if (launch is not null)
            {
                CheckStep(launch.Id, launch.Name, launch.Environment, field + ".launchStep");
            }

            CheckScripts(cleanup, "cleanupSteps");

            void CheckScripts(ImmutableArray<Preparation> scripts, string collection)
            {
                if (scripts.IsDefault)
                {
                    return;
                }

                for (var index = 0; index < scripts.Length; index++)
                {
                    var step = scripts[index];
                    var path = $"{field}.{collection}[{index}]";
                    if (step is null)
                    {
                        Error(path, "Step cannot be null.");
                        continue;
                    }

                    CheckStep(step.Id, step.Name, step.Environment, path);
                    if (step.ScriptType != Preparation.PowerShellScriptType)
                    {
                        Error(path + ".scriptType", "Unsupported script type. Expected 'ps'.");
                    }

                    if (string.IsNullOrWhiteSpace(step.Script))
                    {
                        Error(path + ".script", "Script text is required.");
                    }

                    if (!Enum.IsDefined(step.Mode))
                    {
                        Error(path + ".mode", "Unsupported script execution mode.");
                    }

                    if (!Enum.IsDefined(step.RunCondition))
                    {
                        Error(path + ".runCondition", "Unsupported run condition.");
                    }

                    if (!AreValidLockKeys(step.LockKeys))
                    {
                        Error(path + ".lockKeys", InvalidLockKeys);
                    }
                }
            }

            void CheckStep(string id, string name, ImmutableDictionary<string, string>? environment, string path)
            {
                if (id is null || !IsValidId(id) || !ids.Add(id))
                {
                    Error(path + ".id", "Supply a unique ASCII step ID.");
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    Error(path + ".name", "Step name is required.");
                }

                if (environment?.Keys.Any(string.IsNullOrWhiteSpace) == true)
                {
                    Error(path + ".environment", "Environment variable names must not be blank.");
                }
            }
        }

        void CheckLaunch(Launch launch, string field)
        {
            if (string.IsNullOrWhiteSpace(launch.Executable))
            {
                Error(field + ".executable", "Executable is required.");
            }

            if (!Enum.IsDefined(launch.Shutdown))
            {
                Error(field + ".shutdown", "Unsupported shutdown behavior.");
            }

            if (launch.Shutdown == ShutdownMode.SendStdinLine && !IsValidExitCommand(launch.ExitCommand))
            {
                Error(field + ".exitCommand", "Enter a non-blank exit command on one line.");
            }

            var startupFields = launch.StartupKeyword is not null || launch.StartupTimeoutSeconds is not null;
            var cycleFields = launch.Success is not null || launch.Error is not null || launch.Processing is not null;
            var monitoring = launch.EffectiveMonitoring;
            var valid = Enum.IsDefined(monitoring) && monitoring switch
            {
                MonitoringMode.None => !startupFields && !cycleFields,
                MonitoringMode.StartupReadiness => ValidMarker(launch.StartupKeyword) && launch.StartupTimeoutSeconds is > 0 &&
                                                   !cycleFields,
                MonitoringMode.ContinuousProcessing => !startupFields && ValidMarker(launch.Success) &&
                                                       (launch.Error is null || ValidMarker(launch.Error)) &&
                                                       (launch.Processing is null || ValidMarker(launch.Processing))
            };
            if (!valid)
            {
                Error(field + ".monitoring", "Marker, stream and timeout must match the selected mode.");
            }
        }

        void CheckWatch(LogWatch? watch, string field)
        {
            if (watch is null)
            {
                Error(field, "An enabled watcher requires a watch definition.");
                return;
            }

            if (watch.Id is null || !IsValidId(watch.Id))
            {
                Error(field + ".id", "Supply an ASCII watch ID.");
            }

            var sourcePath = allowSourcePaths && (watch.Folder == CatalogStore.ConfigDirectoryToken ||
                                                  watch.Folder?.StartsWith(
                                                      CatalogStore.ConfigDirectoryToken + "/",
                                                      StringComparison.OrdinalIgnoreCase
                                                  ) == true || watch.Folder?.StartsWith(
                                                      CatalogStore.ConfigDirectoryToken + "\\",
                                                      StringComparison.OrdinalIgnoreCase
                                                  ) == true);
            if (string.IsNullOrWhiteSpace(watch.Folder) || (!sourcePath && !Path.IsPathFullyQualified(watch.Folder)) ||
                watch.Folder.Contains('*') || watch.Folder.Contains('?'))
            {
                Error(field + ".folder", "Supply an absolute folder without wildcards.");
            }

            if (string.IsNullOrWhiteSpace(watch.Mask) || watch.Mask.Any(static character
                    => character is not ('*' or '?') && Path.GetInvalidFileNameChars().Contains(character)
                ))
            {
                Error(field + ".mask", "Supply a filename mask without path characters.");
            }

            if (watch.PollingSeconds < 0)
            {
                Error(field + ".pollingSeconds", "Polling must be nonnegative.");
            }

            if (watch.RetainedLines <= 0)
            {
                Error(field + ".retainedLines", "Retention must be positive.");
            }
        }
    }

    private static bool ValidMarker(Marker? marker) => marker is not null &&
                                                       !string.IsNullOrWhiteSpace(marker.Text) && Enum.IsDefined(marker.Stream);

    public static bool IsValidExitCommand(string? command)
        => !string.IsNullOrWhiteSpace(command) && command.AsSpan().IndexOfAny('\r', '\n', '\0') < 0;

    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    internal static bool AreValidLockKeys(string? keys) => string.IsNullOrWhiteSpace(keys) ||
                                                           keys.Split(
                                                                   Preparation.LockKeySeparator,
                                                                   StringSplitOptions.TrimEntries
                                                               )
                                                               .All(static key => LockKeyPattern().IsMatch(key));

    public static bool IsValidCatalogId(string id)
    {
        var separator = id.IndexOf(':');
        return separator < 0 ? IsValidId(id) : IsValidId(id[..separator]) && IsValidId(id[(separator + 1)..]);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex LockKeyPattern();
}