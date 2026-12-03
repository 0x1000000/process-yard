using System.Diagnostics;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ProcessYard.Core;
using ProcessYard.Core.Preferences;
using ProcessYard.Core.Runtime;

namespace ProcessYard.Automation;

public static class AutomationHost
{
    private static readonly object ToolFailureLogged = new();
    private const string BearerScheme = "Bearer";

    public static async Task<WebApplication> StartAsync(
        CatalogStore catalog,
        ManagerSettings settings,
        RuntimeManager? runtime = null,
        Action? shutdown = null,
        McpInteractionLog? interactionLog = null,
        ILoggerFactory? logging = null,
        Action? countRequest = null)
    {
        if (!ManagerSettingsValidation.TryGetBinding(settings.Binding, out var ip, out var port) || ip is null)
        {
            throw new ArgumentException("Automation requires an HTTP binding on a numeric loopback address.");
        }

        if (!ManagerSettingsValidation.IsValidToken(settings.Token))
        {
            throw new ArgumentException("Automation requires a valid bearer token.");
        }

        var credential = Encoding.UTF8.GetBytes($"{BearerScheme} {settings.Token}");
        var builder = WebApplication.CreateSlimBuilder();
        var logger = logging?.CreateLogger(typeof(AutomationHost).FullName!);
        if (logger is not null)
        {
            // Framework and MCP logs can contain request or exception data.
            builder.Logging.ClearProviders();
        }

        builder.WebHost.ConfigureKestrel(server =>
            {
                // Kestrel adds configured endpoints alongside Listen. Use only the validated loopback listener.
                server.Configure(new ConfigurationBuilder().Build());
                server.Listen(ip, port);
            }
        );
        var contextAccessor = new HttpContextAccessor();
        if (shutdown is not null || logger is not null)
        {
            builder.Services.AddSingleton<IHttpContextAccessor>(contextAccessor);
        }

        var applications = new ManagedApplications(catalog, runtime);
        CatalogTools.Register(
            builder.Services,
            catalog,
            applications,
            runtime,
            () =>
            {
                if (shutdown is null || contextAccessor.HttpContext is not { } context)
                {
                    return false;
                }

                context.Response.OnCompleted(() =>
                    {
                        _ = Task.Run(shutdown);
                        return Task.CompletedTask;
                    }
                );
                return true;
            },
            shutdown is not null,
            interactionLog,
            settings.Token!,
            logger,
            () =>
            {
                if (contextAccessor.HttpContext is { } context)
                {
                    context.Items[ToolFailureLogged] = true;
                }
            },
            countRequest
        );
        var app = builder.Build();

        if (logger is not null)
        {
            app.Use(async (HttpContext context, RequestDelegate next) =>
                {
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        await next(context);
                        var status = context.Response.StatusCode;
                        if (status >= StatusCodes.Status400BadRequest && context.Items.ContainsKey(ToolFailureLogged))
                        {
                            return;
                        }

                        logger.Log(
                            status >= StatusCodes.Status500InternalServerError ? LogLevel.Error :
                            status >= StatusCodes.Status400BadRequest ? LogLevel.Warning :
                            context.Request.Path == AutomationPaths.Mcp ? LogLevel.Debug : LogLevel.Information,
                            "Automation request completed with status {StatusCode} in {ElapsedMilliseconds} ms",
                            status,
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds
                        );
                    }
                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        logger.LogDebug("Automation request was cancelled");
                        throw;
                    }
                    catch (Exception exception)
                    {
                        if (!context.Items.ContainsKey(ToolFailureLogged))
                        {
                            logger.LogError(
                                "Automation request failed ({ErrorType}, {ErrorCode})",
                                exception.GetType().Name,
                                exception.HResult
                            );
                        }

                        throw;
                    }
                }
            );
        }

        app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                var supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
                if (!CryptographicOperations.FixedTimeEquals(credential, supplied))
                {
                    context.Response.Headers.WWWAuthenticate = BearerScheme;
                    await RuntimeRoutes.Error("A valid bearer token is required.", StatusCodes.Status401Unauthorized)
                        .ExecuteAsync(context);
                    return;
                }

                await next(context);
            }
        );

        app.MapMcp(AutomationPaths.Mcp);
        app.MapDiscovery(runtime is not null);
        if (runtime is not null)
        {
            app.MapRuntimeRoutes(runtime);
        }

        app.MapGet(
            AutomationPaths.ManagedApps,
            async context =>
            {
                context.Response.ContentType = MediaTypeNames.Application.Json;
                await JsonSerializer.SerializeAsync(
                    context.Response.Body,
                    CatalogTools.List(applications, catalog.Current),
                    AutomationJson.Default.CatalogObservationArray,
                    context.RequestAborted
                );
            }
        );

        app.MapGet(
            AutomationPaths.ManagedApps + AutomationPaths.ManagedApp,
            async context =>
            {
                var id = context.Request.RouteValues[AutomationParameterNames.Id] as string;
                var entry = CatalogTools.Get(applications, id);
                if (entry is null)
                {
                    await RuntimeRoutes.Error(AutomationMessages.ManagedAppNotFound, StatusCodes.Status404NotFound)
                        .ExecuteAsync(context);
                    return;
                }

                context.Response.ContentType = MediaTypeNames.Application.Json;
                await JsonSerializer.SerializeAsync(
                    context.Response.Body,
                    entry,
                    AutomationJson.Default.CatalogObservation,
                    context.RequestAborted
                );
            }
        );

        try
        {
            // Desktop shutdown can wait for startup, so return the started host without resuming on the UI thread.
            await app.StartAsync().ConfigureAwait(false);
            logger?.LogInformation("Local automation started");
            return app;
        }
        catch
        {
            // Release a failed host and propagate the startup error even if the UI dispatcher has stopped.
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
