using System;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spokes_Server.Core.Modules;

/// <summary>
/// Canonical extension contract for compile-time Spokes server add-on modules.
/// Keeps Spokes_Server completely decoupled from optional modules while sharing one process,
/// one Blazor Server circuit, one /data folder, and one DI container.
/// </summary>
public interface ISpokesModule
{
    /// <summary>
    /// Unique identifier for this module (e.g. "Business").
    /// </summary>
    string ModuleId { get; }

    /// <summary>
    /// Optional edition key exposed in SetupWizard and Licensing (e.g. "Business").
    /// Null for non-edition utility modules.
    /// </summary>
    string? EditionKey => null;

    /// <summary>
    /// Assembly containing Razor components and/or MVC controllers contributed by this module.
    /// Passed to Blazor Router AdditionalAssemblies and MVC AddApplicationPart.
    /// </summary>
    Assembly ComponentAssembly { get; }

    /// <summary>
    /// Evaluates whether this module is currently active for the running server configuration
    /// (for example, checking whether CompanyProfile.Edition equals "Business").
    /// </summary>
    bool IsActive(IServiceProvider services);

    /// <summary>
    /// Registers module repositories, ISpokesDataContext instances, domain services,
    /// hosted services, and module contributor hooks into DI.
    /// </summary>
    void ConfigureServices(IServiceCollection services, IConfiguration configuration);

    /// <summary>
    /// Optional hook to register middleware immediately before UseAuthorization()
    /// (for example, headless PDF RenderTokenMiddleware).
    /// </summary>
    void ConfigurePreAuthMiddleware(WebApplication app) { }

    /// <summary>
    /// Optional hook to map module-specific minimal APIs or SignalR hubs.
    /// </summary>
    void ConfigureEndpoints(IEndpointRouteBuilder app) { }

    /// <summary>
    /// Optional hook invoked during server boot after Database.Initialize() completes.
    /// </summary>
    void OnBoot(IServiceProvider services) { }
}
