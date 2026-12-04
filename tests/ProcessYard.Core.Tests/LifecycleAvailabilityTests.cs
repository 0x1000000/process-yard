using ProcessYard.Core.Runtime;
using ProcessYard.Core.Transitions;
using Xunit;

namespace ProcessYard.Core.Tests;

public sealed class LifecycleAvailabilityTests
{
    [Theory]
    [InlineData(ProcessState.Stopped, false, 1, 0, 0)]
    [InlineData(ProcessState.Stopped, true, 0, 0, 1)]
    [InlineData(ProcessState.Running, false, 0, 1, 1)]
    [InlineData(ProcessState.Stopping, false, 0, 0, 0)]
    public void EntryCountsFollowTreeEligibility(ProcessState state, bool scheduled, int start, int restart, int stop)
    {
        var snapshot = new RunSnapshot(
            "link",
            "application",
            state,
            null,
            null,
            0
        ) { IsScheduled = scheduled };

        Assert.Equal(new LifecycleAvailability(start, restart, stop), LifecycleAvailability.ForEntry(snapshot));
    }

    [Fact]
    public void MissingEntryHasNoEligibleActions()
    {
        Assert.Equal(default, LifecycleAvailability.ForEntry(null));
    }
}