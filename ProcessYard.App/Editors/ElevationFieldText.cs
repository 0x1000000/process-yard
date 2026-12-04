namespace ProcessYard.App.Editors;

internal static class ElevationFieldText
{
    internal const string Label = "Inherit ProcessYard elevation";

    internal const string Hint = """
                                 The step uses the Windows account running ProcessYard, including if
                                 you launched it with different credentials. By default it runs with
                                 standard privileges. Check this to inherit administrator privileges
                                 when ProcessYard already has them. The setting never opens an
                                 elevation prompt. A step that needs administrator privileges can
                                 fail when run with standard privileges.
                                 """;
}