using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ProcessYard.Core.Logs;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Core.Runtime;

public sealed partial class RuntimeManager : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, StartOperation> _restartingTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deletingTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly PreparationLocks _sharedStarts = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Target> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly PreparationLocks _preparationLocks = new();
    private readonly Dictionary<string, List<StartOperation>> _operations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StartOperation> _lastPreparation = new(StringComparer.OrdinalIgnoreCase);
    private readonly CatalogStore catalog;
    private readonly IProcessRunner runner;
    private readonly ManagerSettings settings;
    private readonly ILogger<RuntimeManager>? _logger;
    private readonly Dictionary<string, (LogWatch Definition, LogMonitor Monitor)> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _retiredLogs = [];
    private TaskCompletionSource _runtimeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    public RuntimeManager(
        CatalogStore catalog,
        IProcessRunner runner,
        ManagerSettings settings,
        ILogger<RuntimeManager>? logger = null)
    {
        this.catalog = catalog;
        this.runner = runner;
        this.settings = settings;
        this._logger = logger;
        catalog.Committed += this.UpdateWatches;
        this.UpdateWatches();
    }

    internal Task WaitForRuntimeChangeAsync(CancellationToken cancellationToken)
    {
        lock (this._gate)
        {
            return this._runtimeChanged.Task.WaitAsync(cancellationToken);
        }
    }

    public LogObservation? ReadLog(string id, int maxLines = 20)
    {
        if (maxLines is < OutputReadLimits.MinLines or > OutputReadLimits.MaxLogLines)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLines));
        }

        var observation = this.ReadRetainedLog(id);
        return observation is null || observation.Lines.Length <= maxLines
            ? observation
            : observation with { Lines = observation.Lines[^maxLines..] };
    }

    public LogObservation? ReadRetainedLog(string id)
    {
        var document = this.catalog.Current;
        var entry = Find(document, id);
        if (entry is null)
        {
            return null;
        }

        lock (this._gate)
        {
            if (!this._logs.TryGetValue(Key(TargetOf(document, entry)), out var watch))
            {
                return new(
                    "disabled",
                    null,
                    0,
                    null,
                    [],
                    0,
                    false
                );
            }

            return watch.Monitor.Current;
        }
    }

    public RunSnapshot? Get(string id)
    {
        var document = this.catalog.Current;
        var entry = Find(document, id);
        if (entry is null)
        {
            return null;
        }

        lock (this._gate)
        {
            return this.ReadSnapshot(document, entry);
        }
    }

    public RunSnapshot? Describe(string id)
    {
        lock (this._gate)
        {
            var document = this.catalog.Current;
            if (!document.Applications.Any(entry => Ids.Equals(entry.Id, id)))
            {
                return null;
            }

            var work = new CatalogTopology(document).IndividualStart(id);
            var snapshot = this.ReadSnapshot(document, work.Occurrence);
            var target = this._targets.GetValueOrDefault(Key(work.Target));
            var definition = this.ActiveDefinition(work.Target);
            var shared = this._lastPreparation.GetValueOrDefault(Key(work.Occurrence));
            var steps = new List<StepObservation>();
            foreach (var step in CatalogTopology.SharedSteps(work))
            {
                steps.Add(ObserveStep(step.Id, step.Name, false, shared?.GroupOutput.GetValueOrDefault(step.Id)));
            }

            foreach (var step in definition.PreparationSteps.IsDefault ? [] : definition.PreparationSteps)
            {
                steps.Add(ObserveStep(step.Id, step.Name, false, target?.Buffers.GetValueOrDefault(step.Id)));
            }

            var launch = definition.RunApplication ? definition.LaunchStep : null;
            if (launch is not null)
            {
                steps.Add(
                    ObserveStep(launch.Id, launch.Name, true, target?.Buffers.GetValueOrDefault(launch.Id), snapshot.State)
                );
            }

            if (definition.RunApplication && !definition.CleanupSteps.IsDefaultOrEmpty)
            {
                foreach (var step in definition.CleanupSteps)
                {
                    steps.Add(
                        ObserveStep(step.Id, step.Name, false, target?.Buffers.GetValueOrDefault(step.Id)) with
                        {
                            IsCleanup = true
                        }
                    );
                }
            }

            var log = this._logs.TryGetValue(Key(work.Target), out var watch)
                ? watch.Monitor.Current with { Lines = [] }
                : new LogObservation(
                    "disabled",
                    null,
                    0,
                    null,
                    [],
                    0,
                    false
                );
            return snapshot with
            {
                Steps = steps.ToArray(),
                OutputMonitoringMode = launch?.EffectiveMonitoring ?? MonitoringMode.None,
                StartupTimeoutSeconds = launch?.EffectiveMonitoring == MonitoringMode.StartupReadiness
                    ? launch.StartupTimeoutSeconds
                    : null,
                LogWatch = log
            };
        }
    }

    internal TimeSpan? GetPreparationElapsed(string id, DateTimeOffset now)
    {
        lock (this._gate)
        {
            var document = this.catalog.Current;
            if (Find(document, id) is not { } entry)
            {
                return null;
            }

            var entryKey = Key(entry);
            var operation = this._lastPreparation.GetValueOrDefault(entryKey);
            var waiting = operation?.Waiting.Contains(entryKey) == true;
            var groups = operation?.Requirements.GetValueOrDefault(entryKey) ?? [];
            var targetEntry = TargetOf(document, entry);
            var targetKey = Key(targetEntry);
            var run = this._runs.GetValueOrDefault(targetKey);
            var target = this._targets.GetValueOrDefault(targetKey);
            if (waiting
                    ? operation is null || !groups.Any(group => operation.PreparingGroups.Contains(group.Id))
                    : target?.Snapshot.State != ProcessState.Preparing || run is null)
            {
                return null;
            }

            TimeSpan? elapsed = null;
            if (operation is not null && (waiting || ReferenceEquals(operation, run?.Operation)))
            {
                foreach (var step in CatalogTopology.SharedSteps(new(entry, targetEntry, groups)))
                {
                    Add(operation.GroupOutput.GetValueOrDefault(step.Id));
                }
            }

            if (!waiting && target?.Definition is { PreparationSteps.IsDefaultOrEmpty: false } definition)
            {
                foreach (var step in definition.PreparationSteps)
                {
                    Add(target.Buffers.GetValueOrDefault(step.Id));
                }
            }

            return elapsed;

            void Add(StepRun? step)
            {
                if (step?.StartedAt is { } started)
                {
                    elapsed = (elapsed ?? TimeSpan.Zero) + RunElapsedTime.Between(started, step.FinishedAt ?? now);
                }
            }
        }
    }

    public ImmutableArray<Preparation> GetSharedPreparationSteps(string id)
    {
        var document = this.catalog.Current;
        if (!document.Applications.Any(entry => Ids.Equals(entry.Id, id)))
        {
            return [];
        }

        return CatalogTopology.SharedSteps(new CatalogTopology(document).IndividualStart(id)).ToImmutableArray();
    }

    public Task<bool> SendAppInputAsync(string id, string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<string, CancellationToken, Task<bool>>? write;
        lock (this._gate)
        {
            write = this.FindAppLaunch(id)?.WriteInput;
        }

        return write is null ? Task.FromResult(false) : write(text, cancellationToken);
    }

    public Task<OutputWaitResult> WaitForOutputAsync(
        string id,
        string text,
        long afterSequence,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OutputBuffer? output;
        lock (this._gate)
        {
            output = this.FindAppLaunch(id)?.Output;
        }

        return output is null
            ? Task.FromResult(new OutputWaitResult(OutputWaitOutcome.Unavailable))
            : output.WaitForLineAsync(text, afterSequence, timeout, cancellationToken);
    }

    public OutputPage? ReadOutput(string id, string stepId, long? after = null, int limit = OutputReadLimits.DefaultStepLines)
    {
        if (limit is < OutputReadLimits.MinLines or > OutputReadLimits.MaxStepLines)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        return this.ReadOutputCore(id, stepId, after, limit);
    }

    public OutputPage? ReadRetainedOutput(string id, string stepId) => this.ReadOutputCore(id, stepId, null, null);

    public bool ClearOutput(string id, string stepId)
    {
        lock (this._gate)
        {
            if (!this.TryGetOutput(id, stepId, out var buffer, out _))
            {
                return false;
            }

            buffer?.Clear();
            return true;
        }
    }

    public async Task<TransitionResult<RunSnapshot>?> WaitForStatusAsync(
        string id,
        IEnumerable<ProcessState> states,
        long? after,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var document = this.catalog.Current;
        var entry = Find(document, id);
        if (entry is null)
        {
            return null;
        }

        TransitionHistory<HistoricalSnapshot> history;
        lock (this._gate)
        {
            history = this.GetTarget(TargetOf(document, entry)).History;
        }

        var result = await history.WaitAsync(states, after, timeout, cancellationToken);
        if (result.Observation is not { } observation)
        {
            return new(result.Outcome, null);
        }

        var historical = observation.Snapshot;
        var shared = historical.SharedSteps.GetValueOrDefault(Key(entry)) ?? [];
        var snapshot = historical.Target with
        {
            Id = entry.Id, TargetId = TargetOf(document, entry).Id, Steps = [.. shared, .. historical.Target.Steps ?? []]
        };
        return new(result.Outcome, new(observation.Sequence, observation.State, snapshot, observation.Exited));
    }

    public Task DeleteEntryAsync(string id, CancellationToken cancellationToken = default)
        => this.DeleteEntryAsync(id, expectedLink: null, cancellationToken);

    public async Task DeleteEntryAsync(string id, bool? expectedLink, CancellationToken cancellationToken = default)
    {
        string? reserved = null;
        try
        {
            await this.catalog.CommitAsync(
                id,
                document =>
                {
                    lock (this._gate)
                    {
                        if (expectedLink is { } link &&
                            (Find(document, id) is not { } entry || (entry.TargetId is not null) != link))
                        {
                            throw new KeyNotFoundException($"Unknown catalog ID '{id}' for the requested kind.");
                        }

                        return CatalogEdits.DeleteEntry(
                            document,
                            id,
                            targetId =>
                            {
                                var key = Key(Find(document, targetId)!);
                                if (this._runs.ContainsKey(key) || this._operations.ContainsKey(key) ||
                                    this._restartingTargets.ContainsKey(key) || !this._deletingTargets.Add(key))
                                {
                                    return true;
                                }

                                reserved = key;
                                return false;
                            }
                        );
                    }
                },
                cancellationToken
            );
        }
        finally
        {
            if (reserved is not null)
            {
                lock (this._gate)
                {
                    this._deletingTargets.Remove(reserved);
                    if (!this.catalog.Current.Applications.Any(entry => Ids.Equals(Key(entry), reserved)))
                    {
                        this._targets.Remove(reserved);
                    }
                }
            }
        }
    }

    public Task DeleteGroupAsync(string id, CancellationToken cancellationToken = default)
        => this.catalog.DeleteGroupAsync(id, this.DrainGroupFileAsync, cancellationToken);

    public Task ReloadGroupFileAsync(Guid registrationId, CancellationToken cancellationToken = default)
        => this.catalog.ChangeGroupFileAsync(registrationId, true, this.DrainGroupFileAsync, cancellationToken);

    public Task UnlinkGroupFileAsync(Guid registrationId, CancellationToken cancellationToken = default)
        => this.catalog.ChangeGroupFileAsync(registrationId, false, this.DrainGroupFileAsync, cancellationToken);

    public Task SaveLinkedRootAsync(
        Guid registrationId,
        Group group,
        string groupNamespace,
        Catalog expectedSource,
        CancellationToken cancellationToken = default)
        => this.catalog.ChangeGroupFileAsync(
            registrationId,
            false,
            this.DrainGroupFileAsync,
            cancellationToken,
            groupNamespace,
            group,
            expectedSource
        );

    public Task<WorkResult> StartAsync(string id) => this.StartAsync(id, null);

    internal async Task<WorkResult> StartAsync(string id, RunOptions? options)
    {
        var topology = new CatalogTopology(this.catalog.Current);
        var occurrence = topology.IndividualStart(id) with { Options = options };
        if (options?.Validate(occurrence.Target) is { } error)
        {
            return new(false, error);
        }

        this._logger?.LogInformation("Start requested for {TargetId}", occurrence.Target.Id);
        var result = await this.StartBranchAsync(new(false, [], occurrence), occurrence.Prerequisites.IsEmpty ? null : topology);
        return result.IsEmpty ? new(false, "Start was cancelled.") : result[^1].Result;
    }

    public Task<ImmutableArray<StartObservation>> StartFolderAsync(string? id = null)
    {
        var branch = new CatalogTopology(this.catalog.Current).FolderStart(id);
        this._logger?.LogInformation("Group start requested");
        return this.StartBranchAsync(branch);
    }

    public Task StopAsync(string id)
        => this.StopTargetsAsync([Key(new CatalogTopology(this.catalog.Current).IndividualStart(id).Target)]);

    public Task StopFolderAsync(string? id = null) => this.StopTargetsAsync(
        id is null ? null : new CatalogTopology(this.catalog.Current).FolderStopTargets(id).Select(Key)
    );

    internal LifecycleAvailability GetFolderActionAvailability(string? id)
    {
        lock (this._gate)
        {
            var document = this.catalog.Current;
            if (this._disposed || (id is not null && !document.Groups.Any(group => Ids.Equals(group.Id, id))))
            {
                return default;
            }

            var topology = new CatalogTopology(document);
            var work = SelectOccurrences(topology.FolderStart(id)).ToArray();
            var start = work.Where(occurrence =>
                    {
                        var key = Key(occurrence.Target);
                        return !this._deletingTargets.Contains(key) && !this._operations.ContainsKey(key) &&
                               !this._runs.ContainsKey(key) && !this._restartingTargets.ContainsKey(key) &&
                               this.ReadSnapshot(document, occurrence.Occurrence).CanStart;
                    }
                )
                .Select(static occurrence => Key(occurrence.Target))
                .Distinct(Ids)
                .Count();
            var stopKeys = id is null
                ? this._runs.Keys.Concat(this._operations.Keys).Concat(this._restartingTargets.Keys)
                : topology.FolderStopTargets(id).Select(Key);
            var stop = stopKeys.Distinct(Ids)
                .Count(key => (this._operations.TryGetValue(key, out var operations) && operations.Any(operation
                                  => !operation.TargetCancellation[key].IsCancellationRequested &&
                                     operation.Waiting.Any(occurrence => Ids.Equals(operation.OccurrenceTargets[occurrence], key))
                              )) ||
                              (this._restartingTargets.TryGetValue(key, out var restart) &&
                               !restart.Cancellation.IsCancellationRequested) ||
                              (this._runs.TryGetValue(key, out var run) && !run.Cancellation.IsCancellationRequested &&
                               this._targets[key].Snapshot.FinishedAt is null)
                );
            var restart = work.Select(static occurrence => Key(occurrence.Target))
                .Distinct(Ids)
                .Count(this.CanRestartActiveTarget);
            return new(start, restart, stop);
        }
    }

    public Task<WorkResult> RestartAsync(string id) => this.RestartAsync(id, null);

    internal async Task<WorkResult> RestartAsync(string id, RunOptions? options)
    {
        var topology = new CatalogTopology(this.catalog.Current);
        var occurrence = topology.IndividualStart(id) with { Options = options };
        if (options?.Validate(occurrence.Target) is { } error)
        {
            return new(false, error);
        }

        this._logger?.LogInformation("Restart requested for {TargetId}", occurrence.Target.Id);
        var targetId = Key(occurrence.Target);
        using var cancellation = new CancellationTokenSource();
        var restart = new StartOperation(cancellation);
        lock (this._gate)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            if (this._deletingTargets.Contains(targetId) || this._operations.ContainsKey(targetId) ||
                this._runs.TryGetValue(targetId, out var run) && run.Cancellation.IsCancellationRequested ||
                !this._restartingTargets.TryAdd(targetId, restart))
            {
                this._logger?.LogWarning(
                    "Restart rejected for {TargetId} because another lifecycle operation is pending",
                    occurrence.Target.Id
                );
                return new(false, "The target is already stopping or has another lifecycle operation pending.");
            }
        }

        try
        {
            await this.StopTargetsAsync([targetId], restart);
            var result = await this.StartBranchAsync(
                new(false, [], occurrence),
                occurrence.Prerequisites.IsEmpty ? null : topology,
                cancellation.Token
            );
            return result.IsEmpty ? new(false, "Restart was cancelled.") : result[^1].Result;
        }
        finally
        {
            lock (this._gate)
            {
                this._restartingTargets.Remove(targetId);
                restart.Completion.TrySetResult();
                this.SignalRuntimeChange();
            }
        }
    }

    public async Task<ImmutableArray<StartObservation>> RestartActiveAsync(string? id = null)
    {
        this._logger?.LogInformation("Restart requested for active applications");
        var branch = new CatalogTopology(this.catalog.Current).FolderStart(id);
        var selected = new Dictionary<string, Entry>(Ids);
        using var cancellation = new CancellationTokenSource();
        var reservation = new StartOperation(cancellation);
        StartBranch? restart;
        lock (this._gate)
        {
            ObjectDisposedException.ThrowIf(this._disposed, this);
            restart = SelectActive(branch);
            foreach (var targetId in selected.Keys)
            {
                this._restartingTargets.Add(targetId, reservation);
            }
        }

        if (restart is null)
        {
            return [];
        }

        try
        {
            await this.StopTargetsAsync(selected.Keys, reservation);
            return await this.StartBranchAsync(restart, restartToken: cancellation.Token);
        }
        finally
        {
            lock (this._gate)
            {
                foreach (var targetId in selected.Keys)
                {
                    this._restartingTargets.Remove(targetId);
                }

                reservation.Completion.TrySetResult();
                this.SignalRuntimeChange();
            }
        }

        StartBranch? SelectActive(StartBranch candidate)
        {
            if (candidate.Work is { } work)
            {
                var key = Key(work.Target);
                if (!this.CanRestartActiveTarget(key))
                {
                    return null;
                }

                selected.TryAdd(key, work.Target);
                return candidate;
            }

            var children = candidate.Children.Select(SelectActive).OfType<StartBranch>().ToImmutableArray();
            return children.IsEmpty ? null : candidate with { Children = children };
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] completions;
        lock (this._gate)
        {
            this._disposed = true;
            this.catalog.Committed -= this.UpdateWatches;
            this._retiredLogs.AddRange(this._logs.Values.Select(static watch => watch.Monitor.DisposeAsync().AsTask()));
            this._logs.Clear();
            var operations = this._operations.Values.SelectMany(static items => items)
                .Concat(this._restartingTargets.Values)
                .Distinct()
                .ToArray();
            completions = operations
                .SelectMany(static operation => new[] { operation.Cancellation.CancelAsync(), operation.Completion.Task })
                .Concat(this._runs.Values.SelectMany(static run => new[] { run.Cancellation.CancelAsync(), run.Completion.Task }))
                .Concat(this._retiredLogs)
                .ToArray();
        }

        await Task.WhenAll(completions);
    }

    private async Task DrainGroupFileAsync(Catalog? source, Func<Task> publish)
    {
        var keys = source?.Applications.Where(static entry => entry.TargetId is null).Select(Key).ToArray() ?? [];
        Run[] active;
        lock (this._gate)
        {
            if (keys.Any(this._deletingTargets.Contains))
            {
                throw new InvalidOperationException("An application in the group is already being removed.");
            }

            this._deletingTargets.UnionWith(keys);
            active = keys.Where(this._runs.ContainsKey).Select(key => this._runs[key]).ToArray();
        }

        try
        {
            await this.StopTargetsAsync(keys);
            if (active.FirstOrDefault(static run => run.StopFailure is not null)?.StopFailure is { } failure)
            {
                throw new InvalidOperationException($"A process could not be stopped: {failure}");
            }

            await publish();
        }
        finally
        {
            lock (this._gate)
            {
                this._deletingTargets.ExceptWith(keys);
                var current = this.catalog.Current.Applications.Select(Key).ToHashSet(Ids);
                foreach (var key in keys.Where(key => !current.Contains(key)))
                {
                    this._targets.Remove(key);
                    this._lastPreparation.Remove(key);
                }
            }
        }
    }

    private bool CanRestartActiveTarget(string key)
        => this._runs.TryGetValue(key, out var run) && !run.Cancellation.IsCancellationRequested &&
           !this._restartingTargets.ContainsKey(key) && !this._operations.ContainsKey(key);

    private RunSnapshot ReadSnapshot(Catalog document, Entry entry)
    {
        var targetEntry = TargetOf(document, entry);
        var targetId = Key(targetEntry);
        var snapshot = this._targets.TryGetValue(targetId, out var target)
            ? target.Snapshot with { Id = entry.Id, TargetId = targetEntry.Id }
            : new RunSnapshot(
                entry.Id,
                targetEntry.Id,
                ProcessState.Stopped,
                null,
                null,
                0
            );
        if (this._lastPreparation.TryGetValue(Key(entry), out var last) &&
            last.PrerequisiteFailures.TryGetValue(Key(entry), out var failure))
        {
            snapshot = snapshot with { Activity = RunSnapshot.GroupPreparationFailedActivity, StatusHint = failure };
        }

        var occurrence = Key(entry);
        var waiting = this._operations.GetValueOrDefault(targetId)
            ?.FirstOrDefault(operation => operation.Waiting.Contains(occurrence));
        if (waiting is null)
        {
            var local = snapshot.State == ProcessState.Preparing && target is not null
                ? target.Buffers.Values.FirstOrDefault(static step => step.LockRequest is not null)
                : null;
            return WithLockStatus(snapshot, local);
        }

        var requirements = waiting.Requirements[occurrence];
        var restoring = waiting.Restoring.Contains(occurrence);
        var preparing = requirements.Any(group => waiting.PreparingGroups.Contains(group.Id));
        var scheduled = snapshot with
        {
            IsScheduled = true,
            Activity = restoring ? "Pending restoration" : preparing ? "Preparing group" : "Scheduled",
            StatusHint = null
        };
        var shared = requirements.SelectMany(group => group.PreparationSteps.IsDefaultOrEmpty
                ? Enumerable.Empty<StepRun?>()
                : group.PreparationSteps.Select(step
                    => waiting.GroupOutput.GetValueOrDefault(CatalogTopology.SharedStepId(group, step))
                )
            )
            .FirstOrDefault(static step => step?.LockRequest is not null);
        return WithLockStatus(scheduled, shared);

        static RunSnapshot WithLockStatus(RunSnapshot snapshot, StepRun? step)
        {
            var keys = step?.LockRequest?.GetBlockingKeys();
            return string.IsNullOrEmpty(keys)
                ? snapshot
                : snapshot with { State = ProcessState.WaitingForLock, Activity = $"Waiting for lock ({keys})" };
        }
    }

    private async Task<WorkResult> PrepareGroupAsync(StartOperation operation, Group group, CancellationToken cancellationToken)
    {
        lock (this._gate)
        {
            operation.PreparingGroups.Add(group.Id);
            this.SignalRuntimeChange();
        }

        try
        {
            using var orderedRequest = operation.PreparationOrder?.BeginGroup(group);
            if (orderedRequest is not null)
            {
                await orderedRequest.Granted.Task.WaitAsync(cancellationToken);
            }

            return await RunStepsAsync();
        }
        finally
        {
            lock (this._gate)
            {
                operation.PreparingGroups.Remove(group.Id);
                this.SignalRuntimeChange();
            }
        }

        async Task<WorkResult> RunStepsAsync()
        {
            var (result, _) = await this.RunScriptStepsAsync(
                group.Id,
                operation.GroupScopes[group.Id],
                group.PreparationSteps,
                true,
                CaptureGroupStep,
                "Group step",
                cancellationToken
            );
            return result;

            StepRun CaptureGroupStep(Preparation step)
            {
                var stepId = CatalogTopology.SharedStepId(group, step);
                var execution = this.CreateStep(group.Id, stepId, startedAt: null);
                lock (this._gate)
                {
                    operation.GroupOutput.Add(stepId, execution);
                }

                return execution;
            }
        }
    }

    private async Task<WorkResult> StartTargetAsync(
        StartOperation operation,
        StartOccurrence occurrence,
        CancellationToken cancellationToken)
    {
        var entry = occurrence.Target;
        if (operation.PreparationOrder?.GetItem(occurrence) is { } item)
        {
            // A link and its target can share the same runtime run. Admit them in order
            // so a later placement cannot occupy the run while waiting for the earlier one.
            await item.Previous.WaitAsync(cancellationToken);
        }

        while (true)
        {
            Run run;
            Target? newTarget = null;
            bool joinsStartup;
            lock (this._gate)
            {
                ObjectDisposedException.ThrowIf(this._disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (this._deletingTargets.Contains(Key(entry)))
                {
                    this._logger?.LogWarning(
                        "Start rejected for {TargetId} because the application is being removed or reloaded",
                        entry.Id
                    );
                    return new(false, "The application is being removed or reloaded.");
                }

                this._runs.TryGetValue(Key(entry), out var active);
                if (active is null)
                {
                    var target = this.GetTarget(entry);
                    target.Definition = entry;
                    target.Buffers.Clear();
                    target.Launch = null;
                    run = new(occurrence, operation);
                    this._runs.Add(Key(entry), run);
                    target.Snapshot = target.Snapshot with
                    {
                        StartedAt = DateTimeOffset.UtcNow,
                        FinishedAt = null,
                        Activity = entry.RunApplication ? null : "Running script"
                    };
                    this.Publish(target, ProcessState.Preparing);
                    newTarget = target;
                }
                else
                {
                    run = active;
                }

                joinsStartup = active is null || (entry.RunApplication && !run.Cancellation.IsCancellationRequested &&
                                                  this.GetTarget(entry).Snapshot.State is not (ProcessState.Completed
                                                      or ProcessState.Failed or ProcessState.Stopped));
                if (joinsStartup)
                {
                    operation.Waiting.Remove(Key(occurrence.Occurrence));
                    this.SignalRuntimeChange();
                }
            }

            if (newTarget is not null)
            {
                _ = this.ExecuteAsync(entry, newTarget, run);
            }

            if (joinsStartup)
            {
                return await AwaitStartup(run, cancellationToken);
            }

            await run.Completion.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task<ImmutableArray<StartObservation>> StartBranchAsync(
        StartBranch branch,
        CatalogTopology? sharedStartTopology = null,
        CancellationToken restartToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(restartToken);
        var operation = new StartOperation(cancellation);
        var remainingByTarget = new Dictionary<string, int>(Ids);
        lock (this._gate)
        {
            if (cancellation.IsCancellationRequested)
            {
                return [];
            }

            ObjectDisposedException.ThrowIf(this._disposed, this);
            var occurrences = SelectOccurrences(branch).ToArray();
            var existingTargets = this.catalog.Current.Applications.Select(Key).ToHashSet(Ids);
            if (occurrences.Any(work
                    => this._deletingTargets.Contains(Key(work.Target)) || !existingTargets.Contains(Key(work.Target))
                ))
            {
                this._logger?.LogWarning("Start rejected because a selected managed target was removed or is being removed");
                return occurrences.Select(static work => new StartObservation(
                            work,
                            new(false, "A selected target was removed or is being removed."),
                            null
                        )
                    )
                    .ToImmutableArray();
            }

            Register(occurrences);
        }

        PreparationLocks.Request? coordination = null;
        try
        {
            if (sharedStartTopology is not null && branch.Work is { } requested)
            {
                coordination = this._sharedStarts.Enqueue(
                    requested.LockScope,
                    requested.Prerequisites.Select(static group => group.Id).ToArray()
                );
                using var cancelCoordination = cancellation.Token.Register(coordination.CancelPending);
                await coordination.Granted.Task.WaitAsync(cancellation.Token);
                Task[] peerCleanup;
                lock (this._gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var peers = this.AffectedPeers(sharedStartTopology, requested);
                    Register(peers.Select(static peer => peer.Work));
                    operation.Restoring.UnionWith(peers.Select(static peer => Key(peer.Work.Occurrence)));
                    this.SignalRuntimeChange();
                    peerCleanup = peers.SelectMany(peer => this.StopRun(Key(peer.Work.Target), peer.Run)).ToArray();
                    if (peers.Length > 0)
                    {
                        branch = new(
                            false,
                            [
                                .. peers.Select(static peer => new StartBranch(
                                        false,
                                        [],
                                        peer.Work with { Options = peer.Run.Occurrence.Options }
                                    )
                                ),
                                branch
                            ],
                            null
                        );
                    }
                }

                await Task.WhenAll(peerCleanup);
            }

            if (sharedStartTopology is null && branch.Work is null)
            {
                operation.PreparationOrder = new(SelectOccurrences(branch));
            }

            return await new StartScheduler(
                new OperationExecutor(this, operation),
                RecordPrerequisiteFailure,
                this._logger,
                this._preparationLocks.BeginDispatch,
                work => operation.TargetCancellation[Key(work.Target)].Token,
                group => operation.GroupCancellation[group.Id].Token,
                work => operation.PreparationOrder?.Finish(work)
            ).RunAsync(branch, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            this._logger?.LogDebug("Managed start operation was cancelled");
            return [];
        }
        finally
        {
            lock (this._gate)
            {
                foreach (var target in remainingByTarget.Keys)
                {
                    RemoveRegistration(target);
                }

                foreach (var source in operation.TargetCancellation.Values.Concat(operation.GroupCancellation.Values))
                {
                    source.Dispose();
                }

                operation.Completion.TrySetResult();
                this.SignalRuntimeChange();
            }

            coordination?.Dispose();
        }

        void RecordPrerequisiteFailure(StartObservation failure)
        {
            lock (this._gate)
            {
                var id = Key(failure.Work.Occurrence);
                operation.PrerequisiteFailures[id] = failure.Result.Detail ?? "A required group step did not succeed.";
                operation.Waiting.Remove(id);
                var target = Key(failure.Work.Target);
                if (--remainingByTarget[target] == 0)
                {
                    remainingByTarget.Remove(target);
                    RemoveRegistration(target);
                }

                this.SignalRuntimeChange();
            }
        }

        void Register(IEnumerable<StartOccurrence> occurrences)
        {
            foreach (var occurrence in occurrences)
            {
                this._lastPreparation[Key(occurrence.Occurrence)] = operation;
                operation.Waiting.Add(Key(occurrence.Occurrence));
                var occurrenceKey = Key(occurrence.Occurrence);
                operation.Requirements[occurrenceKey] = occurrence.Prerequisites;
                var target = Key(occurrence.Target);
                operation.OccurrenceTargets[occurrenceKey] = target;
                if (!operation.TargetCancellation.ContainsKey(target))
                {
                    operation.TargetCancellation.Add(target, CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token));
                }

                foreach (var group in occurrence.Prerequisites)
                {
                    if (!operation.GroupCancellation.ContainsKey(group.Id))
                    {
                        operation.GroupCancellation.Add(
                            group.Id,
                            CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token)
                        );
                        operation.GroupScopes.Add(group.Id, occurrence.LockScope);
                    }
                }

                var remaining = remainingByTarget.GetValueOrDefault(target);
                remainingByTarget[target] = remaining + 1;
                if (remaining != 0)
                {
                    continue;
                }

                if (!this._operations.TryGetValue(target, out var operations))
                {
                    operations = [];
                    this._operations.Add(target, operations);
                }

                operations.Add(operation);
            }

            this.SignalRuntimeChange();
        }

        void RemoveRegistration(string target)
        {
            var operations = this._operations[target];
            operations.Remove(operation);
            if (operations.Count == 0)
            {
                this._operations.Remove(target);
            }
        }
    }

    private (StartOccurrence Work, Run Run)[] AffectedPeers(CatalogTopology topology, StartOccurrence requested)
    {
        var sharedGroups = requested.Prerequisites.Select(static group => group.Id).ToHashSet(Ids);
        return topology.OrderedOccurrences()
            .Where(work => !Ids.Equals(work.Target.Id, requested.Target.Id) &&
                           work.Prerequisites.Any(group => sharedGroups.Contains(group.Id))
            )
            .Select(work => (Work: work, Run: this._runs.GetValueOrDefault(Key(work.Target))))
            .Where(peer => peer.Run is { } run && Ids.Equals(Key(run.Occurrence.Occurrence), Key(peer.Work.Occurrence)) &&
                           !run.Cancellation.IsCancellationRequested && IsLive(this.GetTarget(peer.Work.Target).Snapshot.State)
            )
            .Select(static peer => (peer.Work, peer.Run!))
            .ToArray();
    }

    private static bool IsLive(ProcessState state) => state is ProcessState.Running or ProcessState.AwaitingStartupKeyword
        or ProcessState.StartupTimedOut or ProcessState.Processing or ProcessState.WaitingAfterSuccess
        or ProcessState.WaitingAfterFailure or ProcessState.CleaningUp;

    private IEnumerable<Task> StopRun(string targetId, Run run)
    {
        if (!run.Cancellation.IsCancellationRequested)
        {
            var target = this._targets[targetId];
            if (target.Snapshot.State == ProcessState.CleaningUp)
            {
                this.Publish(target, ProcessState.Stopping, target.Snapshot.ExitCode, target.Snapshot.Failure);
            }
            else
            {
                this.Publish(target, ProcessState.Stopping);
            }
        }

        return [run.Cancellation.CancelAsync(), run.Completion.Task];
    }

    private async Task StopTargetsAsync(IEnumerable<string>? targets, StartOperation? exempt = null)
    {
        this._logger?.LogDebug("Stopping managed targets");
        var cleanup = new List<Task>();
        lock (this._gate)
        {
            // The root action includes owned work accepted under a previously committed catalog.
            foreach (var targetId in targets ?? this._runs.Keys.Concat(this._operations.Keys)
                         .Concat(this._restartingTargets.Keys)
                         .Distinct(Ids))
            {
                if (this._restartingTargets.TryGetValue(targetId, out var restart) && !ReferenceEquals(exempt, restart))
                {
                    cleanup.Add(restart.Cancellation.CancelAsync());
                    cleanup.Add(restart.Completion.Task);
                }

                if (this._operations.TryGetValue(targetId, out var operations))
                {
                    foreach (var operation in operations)
                    {
                        if (operation.TargetCancellation.All(pair
                                => Ids.Equals(pair.Key, targetId) || pair.Value.IsCancellationRequested
                            ))
                        {
                            cleanup.Add(operation.Cancellation.CancelAsync());
                            cleanup.Add(operation.Completion.Task);
                        }

                        cleanup.Add(operation.TargetCancellation[targetId].CancelAsync());
                        operation.Waiting.RemoveWhere(id => Ids.Equals(operation.OccurrenceTargets[id], targetId));
                        foreach (var (groupId, source) in operation.GroupCancellation)
                        {
                            if (!operation.Requirements.Any(requirement
                                    => !operation.TargetCancellation[operation.OccurrenceTargets[requirement.Key]]
                                        .IsCancellationRequested && requirement.Value.Any(group => Ids.Equals(group.Id, groupId))
                                ))
                            {
                                cleanup.Add(source.CancelAsync());
                            }
                        }
                    }

                    this.SignalRuntimeChange();
                }

                if (this._runs.TryGetValue(targetId, out var run))
                {
                    cleanup.AddRange(this.StopRun(targetId, run));
                }
            }
        }

        await Task.WhenAll(cleanup);
        this._logger?.LogInformation("Managed target stop completed");
    }

    private async Task ExecuteAsync(Entry entry, Target target, Run run)
    {
        var started = Stopwatch.GetTimestamp();
        var ranLocalStep = false;
        StepRun? launchRun = null;
        int? processExit = null;
        string? processFailure = null;
        var token = run.Cancellation.Token;
        try
        {
            var (preparation, preparationExit) = await this.RunScriptStepsAsync(
                entry.Id,
                run.Occurrence.LockScope,
                entry.PreparationSteps,
                true,
                step =>
                {
                    ranLocalStep = true;
                    return this.Capture(target, step.Id, startedAt: null);
                },
                "Preparation step",
                token,
                run.Occurrence,
                run.Operation.PreparationOrder?.GetItem(run.Occurrence)?.Requests
            );
            if (!preparation.Succeeded)
            {
                Finish(ProcessState.Failed, preparationExit, preparation.Detail);
                return;
            }

            if (!entry.RunApplication)
            {
                Finish(ProcessState.Stopped);
                return;
            }

            // Candidate registration runs in scheduler order. Keep process creation off its dispatch path.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var launch = entry.LaunchStep ?? throw new InvalidOperationException("Launch settings are required.");
            lock (this._gate)
            {
                launchRun = this.Capture(target, launch.Id, DateTimeOffset.UtcNow);
                target.Launch = launchRun;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task timer = Task.CompletedTask;
            var processStarted = false;
            int exit;
            try
            {
                this._logger?.LogDebug("Dispatching managed launch for {TargetId}", entry.Id);
                var arguments = run.Occurrence.Options?.AdditionalArguments is { IsEmpty: false } additionalArguments
                    ? (launch.Arguments.IsDefault ? additionalArguments : launch.Arguments.AddRange(additionalArguments))
                    : launch.Arguments;
                exit = await this.runner.LaunchWithInputAsync(
                    this.catalog.ResolveLaunch(
                        entry.Id,
                        launch with { Arguments = arguments, Environment = run.Occurrence.ApplyEnvironment(launch.Environment) }
                    ),
                    (processId, writeInput) =>
                    {
                        lock (this._gate)
                        {
                            if (token.IsCancellationRequested)
                            {
                                return;
                            }

                            processStarted = true;
                            launchRun.WriteInput = writeInput;
                            var monitoring = launch.EffectiveMonitoring;
                            if (!Enum.IsDefined(monitoring))
                            {
                                throw new InvalidOperationException("Unsupported monitoring mode.");
                            }

                            var initial = monitoring switch
                            {
                                MonitoringMode.None => ProcessState.Running,
                                MonitoringMode.ContinuousProcessing => ProcessState.Processing,
                                MonitoringMode.StartupReadiness => ProcessState.AwaitingStartupKeyword
                            };
                            this._logger?.LogInformation(
                                "Managed process launched for {TargetId} with state {State}, PID {ProcessId}, after {ElapsedMilliseconds:F1} ms",
                                entry.Id,
                                initial.ToString(),
                                processId,
                                Stopwatch.GetElapsedTime(started).TotalMilliseconds
                            );
                            target.Snapshot = target.Snapshot with { ProcessId = processId };
                            this.Publish(target, initial);
                            if (initial == ProcessState.AwaitingStartupKeyword)
                            {
                                timer = ObserveReadinessDeadlineAsync();
                            }
                            else
                            {
                                run.Startup.TrySetResult(new(true));
                            }
                        }
                    },
                    (stream, text) =>
                    {
                        launchRun.Append(stream, text);
                        lock (this._gate)
                        {
                            if (!token.IsCancellationRequested &&
                                OutputMarkers.Observe(launch, target.Snapshot.State, stream, text) is { } next)
                            {
                                this.Publish(target, next);
                                if (next == ProcessState.Running)
                                {
                                    this._logger?.LogInformation(
                                        "Process readiness confirmed for {TargetId}, PID {ProcessId}, after {ElapsedMilliseconds:F1} ms",
                                        entry.Id,
                                        target.Snapshot.ProcessId,
                                        Stopwatch.GetElapsedTime(started).TotalMilliseconds
                                    );
                                    run.Startup.TrySetResult(new(true));
                                }
                            }
                        }
                    },
                    token
                );
                if (exit == 0)
                {
                    this._logger?.LogInformation(
                        "Managed process exited for {TargetId}, PID {ProcessId}, after {ElapsedMilliseconds:F1} ms",
                        entry.Id,
                        target.Snapshot.ProcessId,
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds
                    );
                }
            }
            finally
            {
                await deadline.CancelAsync();
                await timer;
            }

            var processState = exit == 0 ? ProcessState.Completed : ProcessState.Failed;
            var runCleanup = processStarted && !entry.CleanupSteps.IsDefaultOrEmpty &&
                             entry.CleanupSteps.Any(step => step.ShouldRun(exit == 0));
            lock (this._gate)
            {
                token.ThrowIfCancellationRequested();
                processExit = exit;
                processFailure = exit == 0 ? null : $"Process exited with code {exit}.";
                CompleteLaunch(processState, exit, processFailure);
                if (runCleanup)
                {
                    target.Snapshot = target.Snapshot with { ProcessId = null };
                    this.Publish(target, ProcessState.CleaningUp, exit, processFailure);
                }
            }

            if (runCleanup)
            {
                await this.RunScriptStepsAsync(
                    entry.Id,
                    run.Occurrence.LockScope,
                    entry.CleanupSteps,
                    exit == 0,
                    step => this.Capture(target, step.Id, startedAt: null),
                    "Cleanup step",
                    token,
                    run.Occurrence
                );
            }

            Finish(processState, exit, processFailure);

            async Task ObserveReadinessDeadlineAsync()
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(launch.StartupTimeoutSeconds!.Value), deadline.Token);
                    lock (this._gate)
                    {
                        if (target.Snapshot.State == ProcessState.AwaitingStartupKeyword)
                        {
                            const string Failure = "The startup keyword was not observed before the deadline.";
                            launchRun.Append(OutputStream.Manager, Failure);
                            this.Publish(target, ProcessState.StartupTimedOut);
                            run.Startup.TrySetResult(new(false, Failure));
                        }
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            this._logger?.LogDebug("Execution cancellation observed for {TargetId}", entry.Id);
            this._logger?.LogInformation(
                "Execution stopped for {TargetId}, PID {ProcessId}, after {ElapsedMilliseconds:F1} ms",
                entry.Id,
                target.Snapshot.ProcessId,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds
            );
            if (processExit is { } exit)
            {
                Finish(exit == 0 ? ProcessState.Completed : ProcessState.Failed, exit, processFailure);
            }
            else
            {
                Finish(ProcessState.Stopped, failure: "Start was cancelled.");
            }
        }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested)
            {
                run.StopFailure = exception.Message;
            }

            if (exception is not ManagedProcessStartException)
            {
                this._logger?.LogError(
                    "Execution failed for {TargetId} ({ErrorType}, {ErrorCode})",
                    entry.Id,
                    exception.GetType().Name,
                    exception.HResult
                );
            }

            if (processExit is { } exit)
            {
                Finish(exit == 0 ? ProcessState.Completed : ProcessState.Failed, exit, processFailure);
            }
            else
            {
                Finish(ProcessState.Failed, failure: exception.Message);
            }
        }
        finally
        {
            lock (this._gate)
            {
                this._runs.Remove(Key(entry));
                run.Cancellation.Dispose();
                run.Completion.TrySetResult();
            }
        }

        void Finish(ProcessState state, int? exit = null, string? failure = null)
        {
            lock (this._gate)
            {
                CompleteLaunch(state, exit, failure);
                var scriptResult = target.Snapshot.ScriptResult;
                if (!entry.RunApplication && ranLocalStep)
                {
                    scriptResult = token.IsCancellationRequested ? ScriptRunResult.Cancelled :
                        state == ProcessState.Failed ? ScriptRunResult.Failed : ScriptRunResult.Succeeded;
                }

                target.Snapshot = target.Snapshot with
                {
                    FinishedAt = DateTimeOffset.UtcNow, Activity = null, ScriptResult = scriptResult
                };
                this.Publish(target, state, exit, failure, exited: true);
                run.Startup.TrySetResult(new(failure is null, failure));
            }
        }

        void CompleteLaunch(ProcessState state, int? exit, string? failure)
        {
            if (launchRun is not { FinishedAt: null })
            {
                return;
            }

            if (state == ProcessState.Failed && failure is not null)
            {
                launchRun.Append(OutputStream.Manager, failure);
            }

            launchRun.WriteInput = null;
            launchRun.Finish(state, exit);
            launchRun.Output.Complete();
        }
    }

    private async Task<(WorkResult Result, int? ExitCode)> RunScriptStepsAsync(
        string ownerId,
        string scope,
        ImmutableArray<Preparation> steps,
        bool previousSucceeded,
        Func<Preparation, StepRun> capture,
        string stepLabel,
        CancellationToken token,
        StartOccurrence? placement = null,
        IReadOnlyDictionary<string, PreparationLocks.Request>? orderedRequests = null)
    {
        var result = new WorkResult(previousSucceeded);
        int? exitCode = null;
        foreach (var step in steps.IsDefault ? [] : steps)
        {
            using var orderedRequest = orderedRequests?.GetValueOrDefault(step.Id);
            token.ThrowIfCancellationRequested();
            if (!step.ShouldRun(result.Succeeded))
            {
                continue;
            }

            var configured = placement is null ? step : step with { Environment = placement.ApplyEnvironment(step.Environment) };
            var execution = capture(step);
            string? failure;
            try
            {
                (exitCode, failure) = await this.RunPreparationAsync(
                    ownerId,
                    scope,
                    configured,
                    execution,
                    token,
                    orderedRequest
                );
                if (failure is null && exitCode is not (null or 0))
                {
                    failure = $"{stepLabel} '{step.Name}' exited with code {exitCode}.";
                }
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is not OperationCanceledException)
            {
                exitCode = null;
                failure = exception.Message;
            }

            result = new(failure is null, failure);
        }

        return (result, exitCode);
    }

    private StepRun Capture(Target target, string stepId, DateTimeOffset? startedAt)
    {
        lock (this._gate)
        {
            var step = this.CreateStep(target.Snapshot.TargetId, stepId, startedAt);
            target.Buffers[stepId] = step;
            return step;
        }
    }

    private StepRun CreateStep(string targetId, string id, DateTimeOffset? startedAt)
        => new(new(targetId, id, this.settings.RetainedLines, this.settings.RetainedCharacters), startedAt);

    private async Task<(int? ExitCode, string? Timeout)> RunPreparationAsync(
        string ownerId,
        string scope,
        Preparation definition,
        StepRun step,
        CancellationToken token,
        PreparationLocks.Request? orderedRequest)
    {
        var keys = definition.GetLockKeys();
        using var deadline = keys.Length == 0 ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline?.CancelAfter(PreparationLockTimeout.Duration(this.settings.PreparationLockTimeoutTenths));
        var executionToken = deadline?.Token ?? token;
        var state = ProcessState.Failed;
        int? exit = null;
        string? diagnostic = null;
        try
        {
            if (orderedRequest is not null)
            {
                orderedRequest.Activate();
                await WaitForLockAsync(orderedRequest);
            }

            using var request = keys.Length == 0 ? null : this._preparationLocks.Enqueue(scope, keys);
            if (request is not null)
            {
                await WaitForLockAsync(request);
            }

            executionToken.ThrowIfCancellationRequested();
            lock (this._gate)
            {
                step.Start();
                this.SignalRuntimeChange();
            }

            this._logger?.LogDebug("Starting preparation for {TargetId}, step {StepId}", ownerId, definition.Id);
            var resolved = this.catalog.ResolvePreparation(ownerId, definition);
            exit = await Task.Run(() => this.runner.PrepareAsync(resolved, step.Append, executionToken), executionToken);
            deadline?.Token.ThrowIfCancellationRequested();
            if (exit is not (null or 0))
            {
                diagnostic = $"Preparation step '{definition.Name}' exited with code {exit}.";
            }
            else
            {
                this._logger?.LogInformation("Preparation finished for {TargetId}, step {StepId}", ownerId, definition.Id);
            }

            state = exit is null or 0 ? ProcessState.Completed : ProcessState.Failed;
            return (exit, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            state = ProcessState.Stopped;
            exit = null;
            throw;
        }
        catch (OperationCanceledException) when (deadline?.IsCancellationRequested == true)
        {
            state = ProcessState.PreparationTimedOut;
            exit = null;
            var duration = PreparationLockTimeout.Format(this.settings.PreparationLockTimeoutTenths);
            diagnostic = $"Preparation step '{definition.Name}' timed out after {duration}.";
            return (null, diagnostic);
        }
        catch (Exception exception)
        {
            state = token.IsCancellationRequested ? ProcessState.Stopped : ProcessState.Failed;
            exit = null;
            diagnostic = $"Preparation step '{definition.Name}' failed: {exception.Message}";
            throw;
        }
        finally
        {
            lock (this._gate)
            {
                var finished = step.Finish(state, exit);
                if (diagnostic is not null)
                {
                    step.Append(OutputStream.Manager, diagnostic);
                }

                if (step.StartedAt is { } started)
                {
                    var elapsed = RunElapsedTime.Format(RunElapsedTime.Between(started, finished));
                    step.Append(OutputStream.Manager, $"Elapsed time: {elapsed}");
                }

                this.SignalRuntimeChange();
            }
        }

        async Task WaitForLockAsync(PreparationLocks.Request request)
        {
            if (request.Granted.Task.IsCompletedSuccessfully)
            {
                return;
            }

            using var cancelRequest = executionToken.UnsafeRegister(
                static value => ((PreparationLocks.Request)value!).CancelPending(),
                request
            );
            lock (this._gate)
            {
                step.WaitForLock(request);
                this.SignalRuntimeChange();
            }

            await request.Granted.Task.WaitAsync(executionToken);
        }
    }

    private static StepObservation ObserveStep(
        string id,
        string name,
        bool isLaunch,
        StepRun? step,
        ProcessState launchState = ProcessState.Stopped)
    {
        var page = step?.Output.Read(limit: 1);
        return new(
            id,
            name,
            isLaunch,
            step is null ? ProcessState.Stopped : isLaunch && step.FinishedAt is null ? launchState : step.State,
            step?.StartedAt,
            step?.FinishedAt,
            step?.ExitCode,
            page is { Entries.IsEmpty: false },
            page?.Truncated == true
        ) { BlockingLockKeys = step?.LockRequest?.GetBlockingKeys() };
    }

    private void UpdateWatches()
    {
        lock (this._gate)
        {
            if (this._disposed)
            {
                return;
            }

            var desired = this.catalog.Current.Applications
                .Where(static entry => entry.TargetId is null && entry.WatchLog && entry.LogWatch is not null)
                .ToDictionary(
                    Key,
                    entry => entry.LogWatch! with { Folder = this.catalog.ResolveSourcePath(entry.Id, entry.LogWatch.Folder)! },
                    Ids
                );
            foreach (var (id, existing) in this._logs.ToArray())
            {
                if (!desired.TryGetValue(id, out var definition) || definition != existing.Definition)
                {
                    this._logs.Remove(id);
                    this._retiredLogs.Add(existing.Monitor.DisposeAsync().AsTask());
                }
            }

            this._retiredLogs.RemoveAll(static task => task.IsCompletedSuccessfully);
            foreach (var (id, definition) in desired)
            {
                if (!this._logs.ContainsKey(id))
                {
                    this._logs.Add(id, (definition, new(definition, this.settings.RetainedCharacters, this._logger)));
                }
            }
        }
    }

    private static Entry? Find(Catalog document, string id)
        => document.Applications.FirstOrDefault(entry => Ids.Equals(entry.Id, id));

    private static Entry TargetOf(Catalog document, Entry entry) => entry.TargetId is { } id ? Find(document, id)! : entry;

    private static string Key(Entry entry) => CatalogEntryIdentity.Get(entry);

    private Target GetTarget(Entry entry)
    {
        var key = Key(entry);
        if (!this._targets.TryGetValue(key, out var target))
        {
            target = new(entry.Id, key);
            this._targets.Add(key, target);
        }

        return target;
    }

    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private static Task<WorkResult> AwaitStartup(Run run, CancellationToken token) => run.Startup.Task.WaitAsync(token);

    private static IEnumerable<StartOccurrence> SelectOccurrences(StartBranch branch)
        => branch.Work is { } work ? [work] : branch.Children.SelectMany(SelectOccurrences);

    // Called under _gate so the returned launch stays bound to this invocation.
    private StepRun? FindAppLaunch(string id)
    {
        var app = this.catalog.Current.Applications.FirstOrDefault(entry => entry.TargetId is null && Ids.Equals(entry.Id, id));
        return app is null ? null : this._targets.GetValueOrDefault(Key(app))?.Launch;
    }

    private OutputPage? ReadOutputCore(string id, string stepId, long? after, int? limit)
    {
        lock (this._gate)
        {
            if (!this.TryGetOutput(id, stepId, out var buffer, out var targetId))
            {
                return null;
            }

            var page = buffer?.Read(after, limit) ?? new([], null, null, false);
            return targetId is not null && page.Entries.Any(line => line.TargetId != targetId)
                ? page with { Entries = page.Entries.Select(line => line with { TargetId = targetId }).ToImmutableArray() }
                : page;
        }
    }

    private bool TryGetOutput(string id, string stepId, out OutputBuffer? buffer, out string? targetId)
    {
        buffer = null;
        targetId = null;
        var document = this.catalog.Current;
        if (!document.Applications.Any(entry => Ids.Equals(entry.Id, id)))
        {
            return false;
        }

        var work = new CatalogTopology(document).IndividualStart(id);
        if (CatalogTopology.SharedSteps(work).Any(step => Ids.Equals(step.Id, stepId)))
        {
            if (this._lastPreparation.TryGetValue(Key(work.Occurrence), out var operation))
            {
                buffer = operation.GroupOutput.GetValueOrDefault(stepId)?.Output;
            }

            return true;
        }

        if (this._targets.TryGetValue(Key(work.Target), out var target) && target.Buffers.TryGetValue(stepId, out var captured))
        {
            buffer = captured.Output;
            targetId = work.Target.Id;
            return true;
        }

        var definition = this.ActiveDefinition(work.Target);
        return (!definition.PreparationSteps.IsDefaultOrEmpty &&
                definition.PreparationSteps.Any(step => Ids.Equals(step.Id, stepId))) ||
               Ids.Equals(definition.LaunchStep?.Id, stepId) || (definition.RunApplication &&
                                                                 !definition.CleanupSteps.IsDefaultOrEmpty &&
                                                                 definition.CleanupSteps.Any(step => Ids.Equals(step.Id, stepId)
                                                                 ));
    }

    private Entry ActiveDefinition(Entry configured)
        => this._runs.TryGetValue(Key(configured), out var run) ? run.Occurrence.Target : configured;

    private sealed class OperationExecutor(RuntimeManager manager, StartOperation operation) : IStartExecutor
    {
        public Task<WorkResult> PrepareGroupAsync(Group group, CancellationToken cancellationToken)
            => manager.PrepareGroupAsync(operation, group, cancellationToken);

        public Task<WorkResult> StartTargetAsync(StartOccurrence occurrence, CancellationToken cancellationToken)
            => manager.StartTargetAsync(operation, occurrence, cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Managed target {TargetId}, PID {ProcessId}, changed from {PreviousState} to {State}"
    )]
    private static partial void LogStateChanged(
        ILogger logger,
        string targetId,
        int? processId,
        ProcessState previousState,
        ProcessState state);

    private void Publish(Target target, ProcessState state, int? exit = null, string? failure = null, bool exited = false)
    {
        var previousState = target.Snapshot.State;
        if (previousState != state && this._logger is { } logger)
        {
            LogStateChanged(logger, target.Snapshot.TargetId, target.Snapshot.ProcessId, previousState, state);
        }

        target.Snapshot = target.Snapshot with
        {
            State = state,
            ExitCode = exit,
            Failure = failure,
            TransitionSequence = target.Snapshot.TransitionSequence + 1,
            ProcessId = exited ? null : target.Snapshot.ProcessId
        };
        var document = this.catalog.Current;
        var definition = target.Definition;
        var steps = new List<StepObservation>();
        var launch = definition is { RunApplication: true } ? definition.LaunchStep : null;
        if (definition is { PreparationSteps.IsDefaultOrEmpty: false })
        {
            foreach (var preparation in definition.PreparationSteps)
            {
                steps.Add(ObserveStep(preparation.Id, preparation.Name, false, target.Buffers.GetValueOrDefault(preparation.Id)));
            }
        }

        if (launch is not null)
        {
            steps.Add(ObserveStep(launch.Id, launch.Name, true, target.Buffers.GetValueOrDefault(launch.Id), state));
        }

        if (definition is { RunApplication: true, CleanupSteps.IsDefaultOrEmpty: false })
        {
            foreach (var step in definition.CleanupSteps)
            {
                steps.Add(
                    ObserveStep(step.Id, step.Name, false, target.Buffers.GetValueOrDefault(step.Id)) with { IsCleanup = true }
                );
            }
        }

        var shared = new Dictionary<string, StepObservation[]>(Ids);
        if (definition is not null)
        {
            foreach (var entry in document.Applications)
            {
                if (!Ids.Equals(Key(TargetOf(document, entry)), target.Key) ||
                    !this._lastPreparation.TryGetValue(Key(entry), out var operation) ||
                    !operation.Requirements.TryGetValue(Key(entry), out var groups) || groups.IsEmpty)
                {
                    continue;
                }

                var applicable = new StartOccurrence(entry, definition, groups);
                shared.Add(
                    Key(entry),
                    CatalogTopology.SharedSteps(applicable)
                        .Select(step => ObserveStep(step.Id, step.Name, false, operation.GroupOutput.GetValueOrDefault(step.Id)))
                        .ToArray()
                );
            }
        }

        var log = this._logs.TryGetValue(target.Key, out var watch)
            ? watch.Monitor.Current with { Lines = [] }
            : new LogObservation(
                "disabled",
                null,
                0,
                null,
                [],
                0,
                false
            );
        var detailed = target.Snapshot with
        {
            ProcessId = null,
            Steps = steps.ToArray(),
            OutputMonitoringMode = launch?.EffectiveMonitoring ?? MonitoringMode.None,
            StartupTimeoutSeconds = launch?.EffectiveMonitoring == MonitoringMode.StartupReadiness
                ? launch.StartupTimeoutSeconds
                : null,
            LogWatch = log
        };
        target.History.Publish(state, new(detailed, shared), exited);
        this.SignalRuntimeChange();
    }

    private void SignalRuntimeChange()
    {
        var previous = this._runtimeChanged;
        this._runtimeChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private sealed class StepRun(OutputBuffer output, DateTimeOffset? startedAt)
    {
        internal OutputBuffer Output { get; } = output;

        internal Func<string, CancellationToken, Task<bool>>? WriteInput { get; set; }

        internal DateTimeOffset? StartedAt { get; private set; } = startedAt;

        internal PreparationLocks.Request? LockRequest { get; private set; }

        internal DateTimeOffset? FinishedAt { get; private set; }

        internal ProcessState State { get; private set; } = ProcessState.Preparing;

        internal int? ExitCode { get; private set; }

        internal void Append(OutputStream stream, string text) => this.Output.Append(stream, text, DateTimeOffset.UtcNow);

        internal void WaitForLock(PreparationLocks.Request request)
        {
            this.LockRequest = request;
            this.StartedAt = null;
            this.State = ProcessState.WaitingForLock;
        }

        internal void Start()
        {
            this.LockRequest = null;
            this.StartedAt = DateTimeOffset.UtcNow;
            this.State = ProcessState.Preparing;
        }

        internal DateTimeOffset Finish(ProcessState state, int? exitCode)
        {
            this.LockRequest = null;
            this.State = state;
            this.ExitCode = exitCode;
            var finished = DateTimeOffset.UtcNow;
            this.FinishedAt = finished;
            return finished;
        }
    }

    private sealed class StartOperation(CancellationTokenSource cancellation)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;

        internal Dictionary<string, CancellationTokenSource> TargetCancellation { get; } = new(Ids);

        internal Dictionary<string, CancellationTokenSource> GroupCancellation { get; } = new(Ids);

        internal Dictionary<string, string> GroupScopes { get; } = new(Ids);

        internal Dictionary<string, string> OccurrenceTargets { get; } = new(Ids);

        internal Dictionary<string, StepRun> GroupOutput { get; } = new(Ids);

        internal Dictionary<string, ImmutableArray<Group>> Requirements { get; } = new(Ids);

        internal Dictionary<string, string> PrerequisiteFailures { get; } = new(Ids);

        internal HashSet<string> Waiting { get; } = new(Ids);

        internal HashSet<string> Restoring { get; } = new(Ids);

        internal HashSet<string> PreparingGroups { get; } = new(Ids);

        internal StartPreparationOrder? PreparationOrder { get; set; }

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Run(StartOccurrence occurrence, StartOperation operation)
    {
        internal StartOccurrence Occurrence { get; } = occurrence;

        internal StartOperation Operation { get; } = operation;

        internal string? StopFailure { get; set; }

        internal CancellationTokenSource Cancellation { get; } = new();

        internal TaskCompletionSource<WorkResult> Startup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record HistoricalSnapshot(RunSnapshot Target, IReadOnlyDictionary<string, StepObservation[]> SharedSteps);

    private sealed class Target(string id, string key)
    {
        internal string Key { get; } = key;

        internal RunSnapshot Snapshot { get; set; } = new(
            id,
            id,
            ProcessState.Stopped,
            null,
            null,
            0
        );

        internal Entry? Definition { get; set; }

        internal TransitionHistory<HistoricalSnapshot> History { get; } = new();

        internal StepRun? Launch { get; set; }

        internal Dictionary<string, StepRun> Buffers { get; } = new(Ids);
    }
}