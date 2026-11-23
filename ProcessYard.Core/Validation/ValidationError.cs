namespace ProcessYard.Core.Validation;

public sealed record ValidationError(string Field, string Message);