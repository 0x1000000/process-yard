using System.Text;
using System.Text.Encodings.Web;
using System.Net.Mime;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ProcessYard.Core;

namespace ProcessYard.Automation;

internal static class DiscoveryRoutes
{
    private const string DocumentNameParameter = "documentName";
    private const string DocumentVersion = "v1";
    private const string OpenApiVersion = "3.1.0";
    private const string ReferencePath = "/scalar";
    private const string CacheControlValue = "no-store";
    private const string OpenApiPathPrefix = "/openapi/";
    private const string OpenApiPathSuffix = ".json";
    private const string OpenApiPath = OpenApiPathPrefix + "{" + DocumentNameParameter + "}" + OpenApiPathSuffix;
    private const string AutomationTitle = "ProcessYard Automation";
    private const string SecuritySchemeName = "bearer";

    private static readonly Operation[] CatalogOperations =
    [
        new(
            HttpMethods.Get,
            AutomationPaths.ManagedApps,
            "List applications and links",
            [StatusCodes.Status200OK, StatusCodes.Status401Unauthorized]
        ),
        new(
            HttpMethods.Get,
            AutomationPaths.ManagedApps + AutomationPaths.ManagedApp,
            "Read an application or link",
            [StatusCodes.Status200OK, StatusCodes.Status401Unauthorized, StatusCodes.Status404NotFound]
        )
    ];

    private static readonly QueryNumber Wait = new(
        AutomationParameterNames.Wait,
        0,
        int.MaxValue,
        AutomationDefaults.WaitSeconds,
        "Seconds to wait for completion. Zero acknowledges immediately."
    );

    private static readonly Operation[] RuntimeOperations =
    [
        new(
            HttpMethods.Post,
            AutomationPaths.ManagedApps + AutomationPaths.Start,
            "Start an application or link",
            [
                StatusCodes.Status200OK, StatusCodes.Status202Accepted, StatusCodes.Status400BadRequest,
                StatusCodes.Status401Unauthorized, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict
            ],
            [Wait]
        ),
        new(
            HttpMethods.Post,
            AutomationPaths.ManagedApps + AutomationPaths.Stop,
            "Stop an application or link",
            [
                StatusCodes.Status200OK, StatusCodes.Status202Accepted, StatusCodes.Status400BadRequest,
                StatusCodes.Status401Unauthorized, StatusCodes.Status404NotFound
            ],
            [Wait]
        ),
        new(
            HttpMethods.Post,
            AutomationPaths.ManagedApps + AutomationPaths.Restart,
            "Restart an application or link",
            [
                StatusCodes.Status200OK, StatusCodes.Status202Accepted, StatusCodes.Status400BadRequest,
                StatusCodes.Status401Unauthorized, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict
            ],
            [Wait]
        ),
        new(
            HttpMethods.Get,
            AutomationPaths.ManagedApps + AutomationPaths.StepOutput,
            "Read console output",
            [
                StatusCodes.Status200OK, StatusCodes.Status400BadRequest, StatusCodes.Status401Unauthorized,
                StatusCodes.Status404NotFound
            ],
            [
                new(AutomationParameterNames.After, 0, long.MaxValue, null, "Exclusive output sequence."),
                new(
                    AutomationParameterNames.Limit,
                    OutputReadLimits.MinLines,
                    OutputReadLimits.MaxStepLines,
                    OutputReadLimits.DefaultStepLines,
                    "Page size."
                )
            ]
        ),
        new(
            HttpMethods.Get,
            AutomationPaths.ManagedApps + AutomationPaths.LogOutput,
            "Read watched file output",
            [
                StatusCodes.Status200OK, StatusCodes.Status400BadRequest, StatusCodes.Status401Unauthorized,
                StatusCodes.Status404NotFound
            ],
            [
                new(
                    AutomationParameterNames.MaxLines,
                    OutputReadLimits.MinLines,
                    OutputReadLimits.MaxLogLines,
                    AutomationDefaults.LogLines,
                    "Maximum number of retained lines."
                )
            ]
        ),
        new(
            HttpMethods.Get,
            AutomationPaths.ManagedApps + AutomationPaths.LogFilePath,
            "Read watched file path and status",
            [StatusCodes.Status200OK, StatusCodes.Status401Unauthorized, StatusCodes.Status404NotFound]
        )
    ];

    internal static void MapDiscovery(this IEndpointRouteBuilder routes, bool hasRuntime)
    {
        Operation[] operations = hasRuntime ? [.. CatalogOperations, .. RuntimeOperations] : CatalogOperations;
        var document = BuildOpenApi(operations);
        var page = BuildReference(operations);
        routes.MapGet(
            OpenApiPath,
            context =>
            {
                if (!Equals(context.Request.RouteValues[DocumentNameParameter], DocumentVersion))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }

                context.Response.ContentType = MediaTypeNames.Application.Json;
                context.Response.Headers.CacheControl = CacheControlValue;
                return context.Response.Body.WriteAsync(document, context.RequestAborted).AsTask();
            }
        );
        routes.MapGet(
            ReferencePath,
            context =>
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = CacheControlValue;
                context.Response.Headers.ContentSecurityPolicy
                    = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
                return context.Response.WriteAsync(page, context.RequestAborted);
            }
        );
    }

    private static byte[] BuildOpenApi(Operation[] operations)
    {
        using var buffer = new MemoryStream();
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartObject();
        json.WriteString("openapi", OpenApiVersion);
        json.WriteStartObject("info");
        json.WriteString("title", AutomationTitle);
        json.WriteString("version", DocumentVersion);
        json.WriteEndObject();
        json.WriteStartArray("security");
        json.WriteStartObject();
        json.WriteStartArray(SecuritySchemeName);
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndArray();
        json.WriteStartObject("components");
        json.WriteStartObject("securitySchemes");
        json.WriteStartObject(SecuritySchemeName);
        json.WriteString("type", "http");
        json.WriteString("scheme", SecuritySchemeName);
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();

        json.WriteStartObject("paths");
        foreach (var operation in operations)
        {
            json.WriteStartObject(operation.Path);
            json.WriteStartObject(operation.Method.ToLowerInvariant());
            json.WriteString("summary", operation.Summary);
            json.WriteStartArray("parameters");
            if (operation.Path.Contains($"{{{AutomationParameterNames.Id}}}", StringComparison.Ordinal))
            {
                WritePathParameter(AutomationParameterNames.Id);
            }

            if (operation.Path.Contains($"{{{AutomationParameterNames.StepId}}}", StringComparison.Ordinal))
            {
                WritePathParameter(AutomationParameterNames.StepId);
            }

            foreach (var parameter in operation.Query ?? [])
            {
                json.WriteStartObject();
                json.WriteString("name", parameter.Name);
                json.WriteString("in", "query");
                json.WriteString("description", parameter.Description);
                json.WriteStartObject("schema");
                json.WriteString("type", "integer");
                json.WriteNumber("minimum", parameter.Minimum);
                json.WriteNumber("maximum", parameter.Maximum);
                if (parameter.Default is { } value)
                {
                    json.WriteNumber("default", value);
                }

                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartObject("responses");
            foreach (var status in operation.StatusCodes)
            {
                json.WriteStartObject(status.ToString(System.Globalization.CultureInfo.InvariantCulture));
                json.WriteString("description", Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status));
                if (status == StatusCodes.Status202Accepted)
                {
                    json.WriteStartObject("headers");
                    json.WriteStartObject("Location");
                    json.WriteString("description", "Path to the current application observation.");
                    json.WriteStartObject("schema");
                    json.WriteString("type", "string");
                    json.WriteEndObject();
                    json.WriteEndObject();
                    json.WriteEndObject();
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndObject();
        json.WriteEndObject();
        json.Flush();
        return buffer.ToArray();

        void WritePathParameter(string name)
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("in", "path");
            json.WriteBoolean("required", true);
            json.WriteStartObject("schema");
            json.WriteString("type", "string");
            json.WriteEndObject();
            json.WriteEndObject();
        }
    }

    private static string BuildReference(Operation[] operations)
    {
        var page = new StringBuilder(
            $$"""
              <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
              <title>{{AutomationTitle}}</title>
              <style>
              html{color-scheme:light dark}body{max-width:60rem;margin:3rem auto;padding:0 1rem;font:1rem system-ui}
              section{border-block-start:1px solid GrayText;padding-block:1rem}code{overflow-wrap:anywhere}
              </style>
              <main><h1>{{AutomationTitle}}</h1>
              <p>Send the configured bearer credential in the Authorization request header.</p>
              <p><a href="{{OpenApiPathPrefix}}{{DocumentVersion}}{{OpenApiPathSuffix}}">OpenAPI document</a> · <code>{{HttpMethods.Post}} {{AutomationPaths.Mcp}}</code></p>
              """
        );
        var encoder = HtmlEncoder.Default;
        foreach (var operation in operations)
        {
            page.Append("<section><h2>")
                .Append(encoder.Encode(operation.Summary))
                .Append("</h2><code>")
                .Append(operation.Method)
                .Append(' ')
                .Append(encoder.Encode(operation.Path))
                .Append("</code>");
            foreach (var parameter in operation.Query ?? [])
            {
                page.Append("<p><code>")
                    .Append(encoder.Encode(parameter.Name))
                    .Append("</code> ")
                    .Append(encoder.Encode(parameter.Description))
                    .Append("</p>");
            }

            page.Append("</section>");
        }

        return page.Append("</main></html>").ToString();
    }

    private sealed record Operation(string Method, string Path, string Summary, int[] StatusCodes, QueryNumber[]? Query = null);

    private sealed record QueryNumber(string Name, long Minimum, long Maximum, long? Default, string Description);
}