using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.ReverseProxy;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Migrations;

namespace Spokes_Server;

/// <summary>
/// Canonical server bootstrapper shared by standalone Spokes_Server (Family Edition)
/// and composition hosts that register optional compile-time edition modules.
/// </summary>
public static class SpokesServerHost
{
    public static WebApplication BuildApp(string[] args, params ISpokesModule[] modules)
    {
        var moduleList = modules ?? [];
        var moduleRegistry = new SpokesModuleRegistry(moduleList);

        var builder = WebApplication.CreateBuilder(args);

        bool demoMode = builder.Configuration.GetValue<bool>("Spokes_DemoMode");
        bool demoSetup = builder.Configuration.GetValue<bool>("Spokes_DemoSetup");

        if (demoMode && demoSetup)
        {
            throw new InvalidOperationException("CRITICAL CONFIGURATION ERROR: Spokes_DemoMode and Spokes_DemoSetup cannot both be true simultaneously. This is a severe security risk. The application will now crash.");
        }

        // --- DATA PROTECTION & INITIAL CONFIG ---
        var dataPath = builder.Configuration["DataPath"] ?? "Data";
        Console.WriteLine($"[Startup] Using DataPath: {Path.GetFullPath(dataPath)}");

        var keysPath = Path.Combine(dataPath, "keys");
        if (!Directory.Exists(keysPath)) Directory.CreateDirectory(keysPath);

        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
            .SetApplicationName("Spokes_Server");

        // --- MODULE REGISTRY ---
        builder.Services.AddSingleton<ISpokesModuleRegistry>(moduleRegistry);
        foreach (var module in moduleList)
        {
            builder.Services.AddSingleton<ISpokesModule>(module);
        }

        // --- SERVICES REGISTRATION ---
        builder.Services.AddHttpContextAccessor();

        builder.Services.AddCors(options =>
        {
            options.AddPolicy("AllowPublicApi", corsBuilder =>
            {
                corsBuilder.AllowAnyOrigin()
                           .AllowAnyMethod()
                           .AllowAnyHeader();
            });
        });

        // Modular Spokes Subsystem Wiring
        builder.Services.AddSpokesConfiguration(builder.Configuration);
        builder.Services.AddSpokesDatabase();
        builder.Services.AddSpokesCoreServices();
        builder.Services.AddSpokesWebUi(moduleRegistry);
        builder.Services.AddSpokesAuth();
        builder.Services.AddSpokesReverseProxy();

        // Register optional compile-time add-on modules
        foreach (var module in moduleList)
        {
            module.ConfigureServices(builder.Services, builder.Configuration);
        }

        var app = builder.Build();

        // --- HTTP REQUEST PIPELINE ---
        app.UseResponseCompression();
        app.Use(async (context, next) =>
        {
            context.Items["Spokes.RawRemoteIp"] = context.Connection.RemoteIpAddress;
            await next();
        });
        app.UseForwardedHeaders();
        app.Use(async (context, next) =>
        {
            context.Items["Spokes.TransportIsHttps"] = context.Request.IsHttps;

            var publicUrl = context.RequestServices.GetService<Spokes_Server.Core.Data.Repositories.Core.SystemConfigRepository>()?.Get()?.ServerPublicUrl;
            if (!string.IsNullOrWhiteSpace(publicUrl) &&
                Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var publicUri) &&
                string.Equals(publicUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                var rawIp = context.Items.TryGetValue("Spokes.RawRemoteIp", out var ipObj) ? ipObj as System.Net.IPAddress : context.Connection.RemoteIpAddress;
                bool isDirectHttpLoopback = rawIp != null &&
                                            System.Net.IPAddress.IsLoopback(rawIp) &&
                                            !string.Equals(context.Request.Headers["X-Forwarded-Proto"].ToString(), Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                if (!isDirectHttpLoopback)
                {
                    context.Request.Scheme = Uri.UriSchemeHttps;
                }
            }
            await next();
        });
        app.UseSpokesDiagnostics();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
        }

        app.UseSpokesResponseHeaders();
        app.MapStaticAssets().AllowAnonymous().AllowDuringSetup();
        app.UseSpokesSetupRedirect();

        app.UseCors();
        app.UseSpokesCasdoorSignoutCallbackRedirect();

        app.UseAuthentication();
        app.UseSpokesExternalShareBlazorHydration();
        app.UseSpokesSessionRevocation();

        // Pre-authorization module middleware hook (e.g. Business RenderTokenMiddleware)
        foreach (var module in moduleList)
        {
            module.ConfigurePreAuthMiddleware(app);
        }

        app.UseSpokesMobileInterceptors();

        app.UseAuthorization();
        app.UseAntiforgery();
        app.UseSpokesMobileDraftAutoReopen();
        app.UseSpokesLocalization();
        app.UseSpokesFast404Guard();
        app.UseSpokesLandingPageRedirect();

        // --- ENDPOINTS MAPPING ---
        app.MapSpokesEndpoints(moduleRegistry);

        return app;
    }

    public static async Task RunAsync(string[] args, params ISpokesModule[] modules)
    {
        var app = BuildApp(args, modules);

        // CLI Migration Mode
        if (args.Contains("--migrate"))
        {
            await app.Services.InitializeSpokesServerAsync();

            var hostedServices = app.Services.GetServices<IHostedService>();
            var diskService = hostedServices.OfType<DiskPersistenceService>().FirstOrDefault();
            if (diskService != null)
            {
                Console.WriteLine("[Bootloader] Flushing database writes to disk...");
                await diskService.FlushAllAsync();
            }

            Console.WriteLine("[Bootloader] One-time migrations run successfully. Exiting.");
            return;
        }

        await app.RunAsync();
    }
}
