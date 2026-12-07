using System;
using System.IO.Compression;
using System.Linq;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.JSInterop;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Core.Extensions;

public static class WebUiExtensions
{
    public const long DefaultMaxFileUploadSizeBytes = 268435456; // 256MB
    public const long DefaultInteractiveHubMessageSizeLimitBytes = 5 * 1024 * 1024; // 5MB for Blazor circuits
    public const long DefaultSignalRHubMessageSizeLimitBytes = 256 * 1024; // 256KB default for SignalR hubs
    public const long SlideshowHubMessageSizeLimitBytes = 64 * 1024; // 64KB cap on anonymous-callable SlideshowHub

    public static IServiceCollection AddSpokesWebUi(this IServiceCollection services, ISpokesModuleRegistry? moduleRegistry = null)
    {
        services.ConfigureOptions<KestrelServerOptionsSetup>();
        services.ConfigureOptions<FormOptionsSetup>();
        services.ConfigureOptions<HubOptionsSetup>();
        services.ConfigureOptions<CircuitOptionsSetup>();

        services.AddLocalization();

        services.AddRazorComponents()
            .AddInteractiveServerComponents()
            .AddHubOptions(options =>
            {
                options.MaximumReceiveMessageSize = DefaultInteractiveHubMessageSizeLimitBytes;
                options.MaximumParallelInvocationsPerClient = 8;
                options.ClientTimeoutInterval = TimeSpan.FromSeconds(120);
                options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                options.HandshakeTimeout = TimeSpan.FromSeconds(60);
            });

        services.AddResponseCompression(opts =>
        {
            opts.EnableForHttps = true;
            // .NET 9 MapStaticAssets() serves JS with RFC 9239 "text/javascript", which is omitted
            // from ResponseCompressionDefaults.MimeTypes ("application/javascript" only).
            opts.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat([
                "text/javascript",
                "application/x-javascript",
                "text/ecmascript",
                "application/ecmascript",
                "application/manifest+json",
                "audio/wav",
                "audio/x-wav",
                "image/svg+xml",
                "image/x-icon",
                "font/ttf",
                "application/x-font-ttf",
                "font/otf"
            ]);
        });
        services.Configure<BrotliCompressionProviderOptions>(opts =>
        {
            opts.Level = CompressionLevel.Optimal;
        });
        services.Configure<GzipCompressionProviderOptions>(opts =>
        {
            opts.Level = CompressionLevel.Optimal;
        });

        services.AddSignalR(options =>
        {
            options.MaximumReceiveMessageSize = DefaultSignalRHubMessageSizeLimitBytes;
            options.ClientTimeoutInterval = TimeSpan.FromSeconds(120);
            options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            options.HandshakeTimeout = TimeSpan.FromSeconds(60);
        })
        .AddHubOptions<Spokes_Server.Hubs.SlideshowHub>(options =>
        {
            options.MaximumReceiveMessageSize = SlideshowHubMessageSizeLimitBytes;
        });

        services.AddMudServices();

        // Ensure SnackbarConfiguration is Scoped per circuit/session so mobile users changing position
        // does not affect desktop or other user sessions
        services.RemoveAll<MudBlazor.SnackbarConfiguration>();
        services.AddScoped<MudBlazor.SnackbarConfiguration>(sp => new MudBlazor.SnackbarConfiguration
        {
            PositionClass = MudBlazor.Defaults.Classes.Position.BottomLeft,
            NewestOnTop = true,
            ShowTransitionDuration = 200,
            HideTransitionDuration = 200
        });

        var mvcBuilder = services.AddControllers(options =>
        {
            options.Filters.Add<GlobalExceptionFilter>();
        });
        if (moduleRegistry != null)
        {
            foreach (var asm in moduleRegistry.AdditionalComponentAssemblies)
            {
                mvcBuilder.AddApplicationPart(asm);
            }
        }
        services.AddTransient<Spokes_Server.Controllers.FileController>();

        // Presentation Circuit Handlers & User Circuit Context
        services.AddScoped<UserCircuitContext>();
        services.AddScoped<CircuitHandler, PresenceCircuitHandler>();
        services.AddScoped<CircuitHandler, VoiceCircuitHandler>();
        services.AddScoped<CircuitHandler, CultureCircuitHandler>();
        services.AddScoped<CircuitHandler, Spokes_Server.Core.Security.ExternalCircuitLimiter>();

        return services;
    }
}

public class KestrelServerOptionsSetup : IConfigureOptions<KestrelServerOptions>
{
    private readonly IServiceProvider _serviceProvider;

    public KestrelServerOptionsSetup(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public void Configure(KestrelServerOptions options)
    {
        var companyProfiles = _serviceProvider.GetService<CompanyProfileRepository>();
        var maxFileUploadSize = companyProfiles?.Get()?.MaxFileUploadSizeBytes ?? WebUiExtensions.DefaultMaxFileUploadSizeBytes;
        options.Limits.MaxRequestBodySize = maxFileUploadSize;
    }
}

public class FormOptionsSetup : IConfigureOptions<FormOptions>
{
    private readonly IServiceProvider _serviceProvider;

    public FormOptionsSetup(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public void Configure(FormOptions options)
    {
        var companyProfiles = _serviceProvider.GetService<CompanyProfileRepository>();
        var maxFileUploadSize = companyProfiles?.Get()?.MaxFileUploadSizeBytes ?? WebUiExtensions.DefaultMaxFileUploadSizeBytes;
        options.MultipartBodyLengthLimit = maxFileUploadSize;
    }
}

public class HubOptionsSetup : IConfigureNamedOptions<HubOptions>
{
    private readonly IServiceProvider _serviceProvider;

    public HubOptionsSetup(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public void Configure(string? name, HubOptions options)
    {
        Configure(options);
    }

    public void Configure(HubOptions options)
    {
        var systemConfigs = _serviceProvider.GetService<SystemConfigRepository>();
        options.EnableDetailedErrors = systemConfigs?.Get()?.EnableDetailedCircuitErrors ?? false;
    }
}

public class CircuitOptionsSetup : IConfigureOptions<CircuitOptions>
{
    private readonly IServiceProvider _serviceProvider;

    public CircuitOptionsSetup(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public void Configure(CircuitOptions options)
    {
        var systemConfigs = _serviceProvider.GetService<SystemConfigRepository>();
        options.DetailedErrors = systemConfigs?.Get()?.EnableDetailedCircuitErrors ?? false;
        // Mobile WebViews are suspended for long periods while the page stays alive. A retained
        // circuit lets the client resume with Blazor.reconnect() (a few round trips, UI state kept)
        // instead of a full cold start. MaxRetained bounds memory: the oldest disconnected
        // circuits (e.g. orphaned by an OS-killed app) are evicted first.
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromHours(2);
        options.DisconnectedCircuitMaxRetained = 100;
        options.JSInteropDefaultCallTimeout = TimeSpan.FromSeconds(60);
    }
}

/// <summary>
/// Shared JS interop helpers for UI components.
/// </summary>
public static class SpokesJsInteropExtensions
{
    public static bool IsExpectedCircuitLifecycleException(Exception ex) =>
        ex is Microsoft.JSInterop.JSDisconnectedException or TaskCanceledException or ObjectDisposedException or InvalidOperationException;

    public static System.Threading.Tasks.ValueTask InvokeVoidSafeAsync(
        this Microsoft.JSInterop.IJSRuntime js,
        string identifier,
        params object?[]? args) =>
        js.InvokeVoidSafeAsync(identifier, CancellationToken.None, args);

    public static async System.Threading.Tasks.ValueTask InvokeVoidSafeAsync(
        this Microsoft.JSInterop.IJSRuntime js,
        string identifier,
        CancellationToken cancellationToken,
        params object?[]? args)
    {
        try
        {
            await Microsoft.JSInterop.JSRuntimeExtensions.InvokeVoidAsync(js, identifier, cancellationToken, args);
        }
        catch (Exception ex) when (IsExpectedCircuitLifecycleException(ex))
        {
        }
    }

    public static System.Threading.Tasks.ValueTask<T> InvokeSafeAsync<T>(
        this Microsoft.JSInterop.IJSRuntime js,
        string identifier,
        T fallback = default!,
        params object?[]? args) =>
        js.InvokeSafeAsync(identifier, fallback, CancellationToken.None, args);

    public static async System.Threading.Tasks.ValueTask<T> InvokeSafeAsync<T>(
        this Microsoft.JSInterop.IJSRuntime js,
        string identifier,
        T fallback,
        CancellationToken cancellationToken,
        params object?[]? args)
    {
        try
        {
            return await js.InvokeAsync<T>(identifier, cancellationToken, args);
        }
        catch (Exception ex) when (IsExpectedCircuitLifecycleException(ex))
        {
            return fallback;
        }
    }

    public static System.Threading.Tasks.ValueTask InvokeVoidSafeAsync(
        this Microsoft.JSInterop.IJSObjectReference module,
        string identifier,
        params object?[]? args) =>
        module.InvokeVoidSafeAsync(identifier, CancellationToken.None, args);

    public static async System.Threading.Tasks.ValueTask InvokeVoidSafeAsync(
        this Microsoft.JSInterop.IJSObjectReference module,
        string identifier,
        CancellationToken cancellationToken,
        params object?[]? args)
    {
        try
        {
            await Microsoft.JSInterop.JSObjectReferenceExtensions.InvokeVoidAsync(module, identifier, cancellationToken, args);
        }
        catch (Exception ex) when (IsExpectedCircuitLifecycleException(ex))
        {
        }
    }

    public static System.Threading.Tasks.ValueTask<T> InvokeSafeAsync<T>(
        this Microsoft.JSInterop.IJSObjectReference module,
        string identifier,
        T fallback = default!,
        params object?[]? args) =>
        module.InvokeSafeAsync(identifier, fallback, CancellationToken.None, args);

    public static async System.Threading.Tasks.ValueTask<T> InvokeSafeAsync<T>(
        this Microsoft.JSInterop.IJSObjectReference module,
        string identifier,
        T fallback,
        CancellationToken cancellationToken,
        params object?[]? args)
    {
        try
        {
            return await Microsoft.JSInterop.JSObjectReferenceExtensions.InvokeAsync<T>(module, identifier, cancellationToken, args);
        }
        catch (Exception ex) when (IsExpectedCircuitLifecycleException(ex))
        {
            return fallback;
        }
    }

    public static async System.Threading.Tasks.ValueTask DisposeSafeAsync(
        this Microsoft.JSInterop.IJSObjectReference? module)
    {
        if (module == null)
        {
            return;
        }

        try
        {
            await module.DisposeAsync();
        }
        catch (Exception ex) when (IsExpectedCircuitLifecycleException(ex))
        {
        }
    }

    public static async System.Threading.Tasks.Task OpenPdfFileInNewTabAsync(
        this Microsoft.JSInterop.IJSRuntime js,
        string pdfPath,
        string fileName)
    {
        var bytes = await System.IO.File.ReadAllBytesAsync(pdfPath);
        await js.OpenPdfBytesInNewTabAsync(bytes, fileName);
    }

    public static async System.Threading.Tasks.Task OpenPdfBytesInNewTabAsync(
        this Microsoft.JSInterop.IJSRuntime js,
        byte[] pdfBytes,
        string fileName)
    {
        var dataUrl = $"data:application/pdf;base64,{Convert.ToBase64String(pdfBytes)}";
        await js.InvokeVoidSafeAsync("window.openBase64InNewTab", dataUrl, fileName);
    }
}
