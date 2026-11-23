namespace ProcessYard.Core;

public sealed class GroupFileChangedException(Guid registrationId, string path)
    : IOException($"'{path}' has changed. Reload the linked group before editing it.")
{
    public Guid RegistrationId { get; } = registrationId;
}
