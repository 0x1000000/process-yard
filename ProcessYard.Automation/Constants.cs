namespace ProcessYard.Automation;

public static class AutomationPaths
{
    public const string Mcp = "/mcp";
    internal const string ManagedApps = "/api/v1/managed-apps";
    internal const string ManagedApp = "/{" + AutomationParameterNames.Id + "}";
    internal const string Start = ManagedApp + "/start";
    internal const string Stop = ManagedApp + "/stop";
    internal const string Restart = ManagedApp + "/restart";
    internal const string StepOutput = ManagedApp + "/steps/{" + AutomationParameterNames.StepId + "}/output";
    internal const string LogOutput = ManagedApp + "/log-output";
    internal const string LogFilePath = ManagedApp + "/log-file-path";
}

internal static class AutomationMessages
{
    internal const string ManagedAppNotFound = "Application or link was not found.";
}

internal static class AutomationDefaults
{
    internal const int WaitSeconds = 60;
    internal const int LogLines = 20;
}

internal static class AutomationParameterNames
{
    internal const string Id = "id";
    internal const string StepId = "stepId";
    internal const string Wait = "wait";
    internal const string Limit = "limit";
    internal const string MaxLines = "maxLines";
    internal const string After = "after";
}

internal static class AutomationItemKinds
{
    internal const string Application = "application";
    internal const string Link = "link";
    internal const string Group = "group";
}

internal static class AutomationToolSchemas
{
    internal const string NoArguments = """{"type":"object","additionalProperties":false}""";

    internal static readonly string WaitProperty = FormattableString.Invariant(
        $$$""" "{{{AutomationParameterNames.Wait}}}":{"type":"integer","minimum":0,"maximum":{{{int.MaxValue}}}} """
    );
}