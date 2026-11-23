namespace ProcessYard.Core.Validation;

public sealed class CatalogValidationException(IReadOnlyList<ValidationError> errors) : Exception(
    string.Join(Environment.NewLine, errors.Select(static error => $"{error.Field}: {error.Message}"))
)
{
    public IReadOnlyList<ValidationError> Errors { get; } = errors;
}