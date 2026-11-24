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
}