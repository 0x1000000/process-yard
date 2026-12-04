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
    ILogger? logger = null,
    Func<IDisposable>? beginDispatch = null,
    Func<StartOccurrence, CancellationToken>? targetToken = null,
    Func<Group, CancellationToken>? groupToken = null,
    Action<StartOccurrence>? onWorkFinished = null)
{
    public async Task<ImmutableArray<StartObservation>> RunAsync(
        StartBranch branch,
        CancellationToken cancellationToken = default)
    {
        var groups = new ConcurrentDictionary<string, SharedPreparation>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return await RunBranchAsync(branch);
        }
        finally
        {
            await Task.WhenAll(groups.Values.Select(static group => group.Completion));
        }

        async Task<ImmutableArray<StartObservation>> RunBranchAsync(StartBranch child)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (child.Work is { } work)
            {
                return [await RunWorkAsync(work)];
            }

            var tasks = new List<Task<ImmutableArray<StartObservation>>>(child.Children.Length);
            Task serial = Task.CompletedTask;
            using (beginDispatch?.Invoke())
            {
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
            }

            var results = await Task.WhenAll(tasks);
            return results.SelectMany(static result => result).ToImmutableArray();
        }

        async Task<ImmutableArray<StartObservation>> RunAfterAsync(Task previous, StartBranch sibling)
        {
            await previous;
            return await RunBranchAsync(sibling);
        }

        async Task<StartObservation> RunWorkAsync(StartOccurrence work)
        {
            var token = targetToken?.Invoke(work) ?? cancellationToken;
            try
            {
                return await RunOccurrenceAsync(work, 0, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new(work, new(false, "Start was cancelled."), null);
            }
            finally
            {
                onWorkFinished?.Invoke(work);
            }
        }

        async Task<StartObservation> RunOccurrenceAsync(StartOccurrence work, int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (index == work.Prerequisites.Length)
            {
                return new(
                    work,
                    await ObserveAsync(() => executor.StartTargetAsync(work, token), "Target startup", work.Target.Id, token),
                    null
                );
            }

            var group = work.Prerequisites[index];
            var preparation = groups.GetOrAdd(group.Id, static _ => new());
            var preparationToken = groupToken?.Invoke(group) ?? cancellationToken;
            return await preparation.ContinueAsync(
                () => ObserveAsync(
                    () => executor.PrepareGroupAsync(group, preparationToken),
                    "Group preparation",
                    group.Id,
                    preparationToken
                ),
                AdvanceAsync,
                beginDispatch,
                token
            );

            async Task<StartObservation> AdvanceAsync(Task<WorkResult> prerequisite)
            {
                token.ThrowIfCancellationRequested();
                var result = await prerequisite;
                if (!result.Succeeded)
                {
                    var failure = new StartObservation(work, result, group.Id);
                    onPrerequisiteFailure?.Invoke(failure);
                    return failure;
                }

                return await RunOccurrenceAsync(work, index + 1, token);
            }
        }

        async Task<WorkResult> ObserveAsync(
            Func<Task<WorkResult>> operation,
            string operationName,
            string subjectId,
            CancellationToken token)
        {
            try
            {
                return await operation();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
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

    private sealed class SharedPreparation
    {
        private readonly Lock _gate = new();
        private readonly Queue<Action<Task<WorkResult>>> _waiting = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<WorkResult>? _result;
        private bool _started;

        internal Task Completion => this._completion.Task;

        internal async Task<StartObservation> ContinueAsync(
            Func<Task<WorkResult>> prepare,
            Func<Task<WorkResult>, Task<StartObservation>> advance,
            Func<IDisposable>? beginDispatch,
            CancellationToken token)
        {
            bool start;
            Task<WorkResult>? result;
            var continuation
                = new TaskCompletionSource<Task<StartObservation>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispatched = 0;
            lock (this._gate)
            {
                result = this._result;
                start = !this._started;
                this._started = true;
                if (result is null)
                {
                    this._waiting.Enqueue(completed =>
                        {
                            if (Interlocked.Exchange(ref dispatched, 1) == 0)
                            {
                                continuation.SetResult(advance(completed));
                            }
                        }
                    );
                }
            }

            if (result is not null)
            {
                return await advance(result);
            }

            if (start)
            {
                _ = this.PrepareAndDispatchAsync(prepare, beginDispatch);
            }

            using var cancellation = token.Register(() =>
                {
                    if (Interlocked.Exchange(ref dispatched, 1) == 0)
                    {
                        continuation.SetCanceled(token);
                    }
                }
            );
            var next = await continuation.Task;
            return await next;
        }

        private async Task PrepareAndDispatchAsync(Func<Task<WorkResult>> prepare, Func<IDisposable>? beginDispatch)
        {
            var result = prepare();
            try
            {
                await result;
            }
            catch (OperationCanceledException) when (result.IsCanceled)
            {
                // The awaiting occurrences observe the same canceled preparation.
            }

            using (beginDispatch?.Invoke())
            {
                while (true)
                {
                    Action<Task<WorkResult>> next;
                    lock (this._gate)
                    {
                        if (!this._waiting.TryDequeue(out var waiting))
                        {
                            this._result = result;
                            break;
                        }

                        next = waiting;
                    }

                    next(result);
                }
            }

            this._completion.SetResult();
        }
    }
}