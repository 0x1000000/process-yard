namespace ProcessYard.Core.Runtime;

public interface IProcessRunner
{
    Task<int?> PrepareAsync(Preparation step, Action<OutputStream, string> output, CancellationToken cancellationToken);

    Task<int> LaunchAsync(
        Launch launch,
        Action started,
        Action<OutputStream, string> output,
        CancellationToken cancellationToken);
}