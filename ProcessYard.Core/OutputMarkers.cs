using System.Text.RegularExpressions;
using ProcessYard.Core.Transitions;

namespace ProcessYard.Core;

internal static partial class OutputMarkers
{
    public static ProcessState? Observe(Launch launch, ProcessState current, OutputStream stream, string line)
    {
        if (stream == OutputStream.Manager)
        {
            return null;
        }

        var text = TerminalSequence().Replace(line, "");
        if (launch.EffectiveMonitoring == MonitoringMode.StartupReadiness &&
            current is ProcessState.AwaitingStartupKeyword or ProcessState.StartupTimedOut &&
            Position(launch.StartupKeyword) >= 0)
        {
            return ProcessState.Running;
        }

        if (launch.EffectiveMonitoring != MonitoringMode.ContinuousProcessing || current is not (ProcessState.Processing
                or ProcessState.WaitingAfterSuccess or ProcessState.WaitingAfterFailure))
        {
            return null;
        }

        var success = Position(launch.Success);
        var error = Position(launch.Error);
        var processing = Position(launch.Processing);
        var rightmost = Math.Max(success, Math.Max(error, processing));
        if (rightmost < 0)
        {
            return null;
        }

        if (processing == rightmost)
        {
            return ProcessState.Processing;
        }

        if (error == rightmost)
        {
            return ProcessState.WaitingAfterFailure;
        }

        return ProcessState.WaitingAfterSuccess;

        int Position(Marker? marker) => marker is not null && (marker.Stream == MarkerStream.Both ||
                                                               marker.Stream == MarkerStream.Stdout &&
                                                               stream == OutputStream.Stdout ||
                                                               marker.Stream == MarkerStream.Stderr &&
                                                               stream == OutputStream.Stderr)
            ? text.LastIndexOf(marker.Text, StringComparison.Ordinal)
            : -1;
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-_])")]
    private static partial Regex TerminalSequence();
}