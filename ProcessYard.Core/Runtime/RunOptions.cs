using System.Collections.Immutable;

namespace ProcessYard.Core.Runtime;

internal sealed record RunOptions(
    ImmutableDictionary<string, string> Environment,
    ImmutableArray<string> AdditionalArguments)
{
    internal string? Validate(Entry target)
    {
        if (this.AdditionalArguments.IsEmpty)
        {
            return null;
        }

        if (!target.RunApplication)
        {
            return "Additional arguments require a main application launch.";
        }

        return BatchLaunch.IsBatchFile(target.LaunchStep?.Executable) &&
               this.AdditionalArguments.Any(static argument => !BatchLaunch.IsValidArgument(argument))
            ? BatchLaunch.InvalidArgument
            : null;
    }

    internal ImmutableDictionary<string, string>? ApplyEnvironment(ImmutableDictionary<string, string>? environment)
    {
        if (this.Environment.IsEmpty)
        {
            return environment;
        }

        // The override dictionary supplies the Windows name comparer even when saved values use another comparer.
        return environment is null ? this.Environment : this.Environment.Clear().SetItems(environment).SetItems(this.Environment);
    }
}
