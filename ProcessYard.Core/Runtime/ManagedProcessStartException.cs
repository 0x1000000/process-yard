namespace ProcessYard.Core.Runtime;

/// <summary>A configured program could not start because of its executable, working directory, or permissions.</summary>
public sealed class ManagedProcessStartException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);
