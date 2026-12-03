namespace ProcessYard.App.Editors;

internal static class ElevationFieldText
{
    internal const string Label = "Inherit ProcessYard elevation";

    internal const string Hint = """
        If ProcessYard is running as administrator, check this box to give
        this step administrator privileges. Leave it unchecked (the default)
        to run the step with standard privileges.

        The step uses ProcessYard's Windows account, including when you
        started ProcessYard with different credentials.

        If ProcessYard is running with standard privileges, either setting
        runs the step with standard privileges. The checkbox never triggers
        a Windows elevation prompt. Steps that require administrator
        privileges can fail when run with standard privileges.
        """;
}
