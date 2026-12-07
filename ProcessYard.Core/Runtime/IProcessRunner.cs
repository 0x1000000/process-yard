namespace ProcessYard.Core.Runtime;

public interface IProcessRunner
{
    Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken);

    Task<int> LaunchAsync(
        Launch launch,
        Action started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken);

    Task<int> LaunchWithProcessIdAsync(
        Launch launch,
        Action<int?> started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
        => this.LaunchAsync(launch, () => started(null), output, cancellationToken);

    Task<int> LaunchWithInputAsync(
        Launch launch,
        Action<int?, Func<string, CancellationToken, Task<bool>>?> started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken)
        => this.LaunchWithProcessIdAsync(launch, id => started(id, null), output, cancellationToken);
}