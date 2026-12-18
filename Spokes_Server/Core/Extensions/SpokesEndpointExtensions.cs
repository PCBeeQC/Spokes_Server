using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Spokes_Server.Components;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Hubs;

namespace Spokes_Server.Core.Extensions;

public static class SpokesEndpointExtensions
{
    public static IEndpointRouteBuilder MapSpokesEndpoints(this IEndpointRouteBuilder app, ISpokesModuleRegistry? moduleRegistry = null)
    {
        // Disallow search engine crawlers from indexing private Spokes instances and demo servers
        app.MapGet("/robots.txt", [AllowAnonymous, AllowDuringSetup] () =>
            Results.Text("User-agent: *\nDisallow: /\n", "text/plain"));

        // Cached static catalog of Material icons for zero-RTT client-side IconPicker
        app.MapGet("/spokesapi/ui/material-icons", [AllowAnonymous, AllowDuringSetup] (
            HttpContext httpContext,
            Spokes_Server.Core.Services.UI.MaterialIconCatalogService catalog) =>
        {
            var etag = catalog.GetETag();
            httpContext.Response.Headers.CacheControl = "public, max-age=86400";
            httpContext.Response.Headers.ETag = etag;

            if (string.Equals(httpContext.Request.Headers.IfNoneMatch.ToString().Trim(), etag, StringComparison.Ordinal))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            return Results.Bytes(catalog.GetCatalogJsonBytes(), "application/json; charset=utf-8");
        });

        // TLS check handlers for Caddy reverse proxy on-demand certificates
        Delegate tlsAskHandler = [AllowAnonymous, AllowDuringSetup] (string? domain, SystemConfigRepository systemConfigs) =>
        {
            if (string.IsNullOrWhiteSpace(domain)) return Results.StatusCode(403);
            
            var config = systemConfigs.Get();
            if (string.IsNullOrWhiteSpace(config.ServerPublicUrl)) return Results.StatusCode(403);

            var expectedDomain = config.ServerPublicUrl.Replace("https://", "").Replace("http://", "").TrimEnd('/');
            var requestedDomain = domain.Replace("https://", "").Replace("http://", "").TrimEnd('/');

            if (expectedDomain.Equals(requestedDomain, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Ok();
            }
            
            return Results.StatusCode(403);
        };

        app.MapGet("/api/tls/ask", tlsAskHandler);
        app.MapGet("/spokesapi/tls/ask", tlsAskHandler);

        // Core App Mappings
        app.MapControllers();
        app.MapReverseProxy().AllowAnonymous();
        app.MapHub<SlideshowHub>("/hubs/slideshow").RequireCors("AllowPublicApi");

        var razorBuilder = app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode();

        if (moduleRegistry != null)
        {
            if (moduleRegistry.AdditionalComponentAssemblies.Count > 0)
            {
                razorBuilder.AddAdditionalAssemblies(moduleRegistry.AdditionalComponentAssemblies.ToArray());
            }

            foreach (var module in moduleRegistry.Modules)
            {
                module.ConfigureEndpoints(app);
            }
        }

        return app;
    }
}
