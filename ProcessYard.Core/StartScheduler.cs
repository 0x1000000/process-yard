using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace ProcessYard.Core;

public sealed record WorkResult(bool Succeeded, string? Detail = null);

public sealed record StartObservation(StartOccurrence Work, WorkResult Result, string? FailedPrerequisite);

internal interface IStartExecutor
{
    Task<WorkResult> PrepareGroupAsync(Group group, CancellationToken cancellationToken);

    Task<WorkResult> StartTargetAsync(StartOccurrence occurrence, CancellationToken cancellationToken);
}

internal sealed class StartScheduler(
    IStartExecutor executor,
    Action<StartObservation>? onPrerequisiteFailure = null,
    ILogger? logger = null)
{
    public async Task<ImmutableArray<StartObservation>> RunAsync(
        StartBranch branch,
        CancellationToken cancellationToken = default)
    {
        var groups = new ConcurrentDictionary<string, Lazy<Task<WorkResult>>>(StringComparer.OrdinalIgnoreCase);
        return await RunBranchAsync(branch);

        async Task<ImmutableArray<StartObservation>> RunBranchAsync(StartBranch child)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Work is { } work)
            {
                return [await RunWorkAsync(work)];
            }

            var tasks = new List<Task<ImmutableArray<StartObservation>>>(child.Children.Length);
            Task serial = Task.CompletedTask;
            foreach (var sibling in child.Children)
            {
                if (sibling.Parallel)
                {
                    tasks.Add(RunBranchAsync(sibling));
                    continue;
                }

                var next = RunAfterAsync(serial, sibling);
                tasks.Add(next);
                serial = next;
            }

            var results = await Task.WhenAll(tasks);
            return results.SelectMany(result => result).ToImmutableArray();
        }

        async Task<ImmutableArray<StartObservation>> RunAfterAsync(Task previous, StartBranch sibling)
        {
            await previous;
            return await RunBranchAsync(sibling);
        }

        async Task<StartObservation> RunWorkAsync(StartOccurrence work)
        {
            foreach (var group in work.Prerequisites)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var prerequisite = groups.GetOrAdd(
                        group.Id,
                        _ => new Lazy<Task<WorkResult>>(() => ObserveAsync(
                                () => executor.PrepareGroupAsync(group, cancellationToken),
                                "Group preparation",
                                group.Id
                            )
                        )
                    )
                    .Value;
                var result = await prerequisite;
                if (!result.Succeeded)
                {
                    var failure = new StartObservation(work, result, group.Id);
                    onPrerequisiteFailure?.Invoke(failure);
                    return failure;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new(
                work,
                await ObserveAsync(() => executor.StartTargetAsync(work, cancellationToken), "Target startup", work.Target.Id),
                null
            );
        }

        async Task<WorkResult> ObserveAsync(Func<Task<WorkResult>> operation, string operationName, string subjectId)
        {
            try
            {
                return await operation();
            }
            catch (Exception exception) when (exception is not OperationCanceledException ||
                                              !cancellationToken.IsCancellationRequested)
            {
                logger?.LogError(
                    "{Operation} failed for {SubjectId} ({ErrorType}, {ErrorCode})",
                    operationName,
                    subjectId,
                    exception.GetType().Name,
                    exception.HResult
                );
                return new(false, exception.Message);
            }
        }
    }
}