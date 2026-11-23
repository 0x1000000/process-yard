namespace ProcessYard.Core.Runtime;

public sealed record ManagedApplicationRow(Entry Occurrence, Entry Target)
{
    public string Name => this.Target.Name ?? this.Target.Id;
}