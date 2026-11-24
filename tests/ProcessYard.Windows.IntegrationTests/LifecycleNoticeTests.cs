using ProcessYard.App.Settings;
using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class LifecycleNoticeTests
{
    [Fact]
    public void AliasAndRepeatedContinuousStatesProduceOneStartAndOneTerminalFailure()
    {
        var tracker = new LifecycleNoticeTracker();
        var stopped = new RunSnapshot(
            "app",
            "app",
            ProcessState.Stopped,
            null,
            null,
            0
        );
        Assert.Empty(tracker.Observe([stopped], true));
        var processing = stopped with
        {
            State = ProcessState.Processing, StartedAt = DateTimeOffset.UnixEpoch, TransitionSequence = 1
        };
        Assert.Equal(
            new LifecycleNotice("app", "Started"),
            Assert.Single(tracker.Observe([processing, processing with { Id = "alias" }], true))
        );
        var waiting = processing with { State = ProcessState.WaitingAfterFailure, TransitionSequence = 2 };
        Assert.Empty(tracker.Observe([waiting], true));
        Assert.Empty(tracker.Observe([waiting with { TransitionSequence = 3 }], true));
        var failed = waiting with
        {
            State = ProcessState.Failed, FinishedAt = DateTimeOffset.UnixEpoch.AddSeconds(2), TransitionSequence = 4
        };
        Assert.Equal(new LifecycleNotice("app", "Failed"), Assert.Single(tracker.Observe([failed], true)));
        Assert.Empty(tracker.Observe([failed], true));
    }

    [Fact]
    public void MutingTracksStartsAndLateReadinessDoesNotRepeatIt()
    {
        var tracker = new LifecycleNoticeTracker();
        var stopped = new RunSnapshot(
            "app",
            "app",
            ProcessState.Stopped,
            null,
            null,
            0
        );
        Assert.Empty(tracker.Observe([stopped], false));
        var timedOut = stopped with
        {
            State = ProcessState.StartupTimedOut, StartedAt = DateTimeOffset.UnixEpoch, TransitionSequence = 2
        };
        Assert.Empty(tracker.Observe([timedOut], true));
        var ready = timedOut with { State = ProcessState.Running, TransitionSequence = 3 };
        Assert.Empty(tracker.Observe([ready], false));
        Assert.Empty(tracker.Observe([ready], true));
        var finished = ready with
        {
            State = ProcessState.Stopped, FinishedAt = DateTimeOffset.UnixEpoch.AddSeconds(10), TransitionSequence = 4
        };
        Assert.Equal(new LifecycleNotice("app", "Stopped"), Assert.Single(tracker.Observe([finished], true)));
    }
}