using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Core.Extensions;

public static class SpokesMiddlewareExtensions
{
    private static readonly JsonSerializerOptions SetupErrorJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Captures startup correlation IDs, client timing metrics, and diagnostic headers for auth paths.
    /// </summary>
    public static IApplicationBuilder UseSpokesDiagnostics(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            string? startupId = null;
            string? cTimes = null;

            if (context.Request.Query.TryGetValue("startup_id", out var startupIdQuery))
            {
                var rawStr = startupIdQuery.ToString();
                if (rawStr.Length < 100 && Regex.IsMatch(rawStr, @"^[a-zA-Z0-9\-_]+$"))
                {
                    startupId = rawStr;
                }
            }
            else if (context.Request.Cookies.TryGetValue("Spokes_Startup_Id", out var startupIdCookie))
            {
                if (startupIdCookie != null && startupIdCookie.Length < 100 && Regex.IsMatch(startupIdCookie, @"^[a-zA-Z0-9\-_]+$"))
                {
                    startupId = startupIdCookie;
                }
            }

            if (context.Request.Query.TryGetValue("c_times", out var cTimesQuery))
            {
                var rawStr = cTimesQuery.ToString();
                if (rawStr.Length < 500 && Regex.IsMatch(rawStr, @"^[a-zA-Z0-9,_:\.\-]+$"))
                {
                    cTimes = rawStr;
                }
            }
            else if (context.Request.Cookies.TryGetValue("Spokes_Client_Times", out var cTimesCookie))
            {
                if (cTimesCookie != null && cTimesCookie.Length < 500 && Regex.IsMatch(cTimesCookie, @"^[a-zA-Z0-9,_:\.\-]+$"))
                {
                    cTimes = cTimesCookie;
                }
            }

            if (string.IsNullOrEmpty(startupId) && SpokesRequestClassifier.IsHtmlPageNavigation(context))
            {
                startupId = $"st-{Guid.NewGuid().ToString("N")[..8]}";
            }

            if (!string.IsNullOrEmpty(startupId))
            {
                context.Items["StartupCorrelationId"] = startupId;
            }

            if (!string.IsNullOrEmpty(cTimes))
            {
                context.Items["ClientLocalTimings"] = cTimes;
            }

            await next(context);
        });
    }

    /// <summary>
    /// Configures caching, no-transform headers to protect SRI integrity, TLS preconnect hints, and razor.js CDN bypass.
    /// </summary>
    public static IApplicationBuilder UseSpokesResponseHeaders(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");

                bool isExternalShareSurface =
                    SpokesRequestClassifier.IsExternalShareRoute(context.Request.Path) ||
                    context.Request.Path.StartsWithSegments("/spokesapi/public", StringComparison.OrdinalIgnoreCase);
                bool isSiloInviteSurface = SpokesRequestClassifier.IsSiloInviteRoute(context.Request.Path);
                if (isExternalShareSurface || isSiloInviteSurface)
                {
                    // External share links use no-referrer; /join/* invite pages use same-origin so third-party
                    // links (App Store / Google Play / IdPs) never receive the invite URL while same-origin
                    // browser form POSTs still transmit a valid Origin header instead of "Origin: null".
                    context.Response.Headers["Referrer-Policy"] = isSiloInviteSurface ? "same-origin" : "no-referrer";
                    context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
                    context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate, no-transform";
                    context.Response.Headers["Pragma"] = "no-cache";
                    context.Response.Headers["Expires"] = "0";
                }

                var contentType = context.Response.ContentType;
                bool isHtml = contentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;
                bool isLikelyPage = string.IsNullOrEmpty(contentType)
                                    && SpokesRequestClassifier.IsHtmlPageNavigation(context);
                bool isRazorJs = context.Request.Path.Value?.EndsWith(".razor.js", StringComparison.OrdinalIgnoreCase) == true;

                if (isHtml || isLikelyPage)
                {
                    context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate, no-transform";
                    context.Response.Headers["Pragma"] = "no-cache";
                    context.Response.Headers["Expires"] = "0";
                }
                else if (isRazorJs)
                {
                    // Collocated Blazor JS modules carry SHA-256 content hashes via AssetExtensions.Bypassed / ImportMap.
                    // Cache immutably ONLY when ?v=<hash> (or a current fingerprinted route) matches the server's live
                    // content hash so updates bust caches immediately while repeat cold starts hit disk cache (0ms RTT).
                    var versionQuery = context.Request.Query["v"].ToString();
                    if (context.Response.StatusCode == StatusCodes.Status200OK &&
                        AssetExtensions.IsCurrentContentVersion(context.Request.Path.Value, versionQuery))
                    {
                        context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable, no-transform";
                        context.Response.Headers.Remove("Pragma");
                        context.Response.Headers.Remove("Expires");
                    }
                    else
                    {
                        context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate, no-transform";
                        context.Response.Headers["Pragma"] = "no-cache";
                        context.Response.Headers["Expires"] = "-1";
                    }
                }
                else if (contentType?.StartsWith("application/javascript", StringComparison.OrdinalIgnoreCase) == true ||
                         contentType?.StartsWith("text/javascript", StringComparison.OrdinalIgnoreCase) == true ||
                         contentType?.StartsWith("text/css", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var cc = context.Response.Headers["Cache-Control"].ToString();
                    if (!string.IsNullOrEmpty(cc) && !cc.Contains("no-transform"))
                    {
                        context.Response.Headers["Cache-Control"] = cc + ", no-transform";
                    }
                    else if (string.IsNullOrEmpty(cc))
                    {
                        context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate, no-transform";
                    }
                }

                // TLS preconnect hint for HTML responses
                if (isHtml)
                {
                    var publicUrl = context.RequestServices.GetService<SystemConfigRepository>()?.Get()?.ServerPublicUrl;
                    var origin = ServerUrlResolver.GetSafeServerBaseUrl(context, publicUrl);
                    if (!string.IsNullOrEmpty(origin))
                    {
                        context.Response.Headers.Append("Link", $"<{origin}>; rel=preconnect");
                    }
                }

                return Task.CompletedTask;
            });

            await next();
        });
    }

    /// <summary>
    /// Enforces wizard redirection if setup is incomplete, or redirects /setup to root when complete.
    /// </summary>
    public static IApplicationBuilder UseSpokesSetupRedirect(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var requestPath = context.Request.Path;

            if (SpokesRequestClassifier.IsBlazorTransportRequest(requestPath)
                || SpokesRequestClassifier.IsStaticAssetPath(requestPath))
            {
                await next(context);
                return;
            }

            var systemConfigs = context.RequestServices.GetRequiredService<SystemConfigRepository>();
            var sysConfig = systemConfigs.Get();
            if (!sysConfig.IsSetupComplete)
            {
                if (SpokesRequestClassifier.IsAllowedDuringSetup(context))
                {
                    await next(context);
                    return;
                }

                if (SpokesRequestClassifier.IsApiOrNonHtmlRequest(context))
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    context.Response.Headers.CacheControl = "no-store";
                    var payload = SpokesResult.Failure("Server initial setup is not complete.", "SETUP_REQUIRED");
                    await JsonSerializer.SerializeAsync(context.Response.Body, payload, SetupErrorJsonOptions, context.RequestAborted);
                    return;
                }

                context.Response.Redirect("/setup");
                return;
            }

            if (requestPath.StartsWithSegments("/setup", StringComparison.OrdinalIgnoreCase))
            {
                if (!requestPath.StartsWithSegments("/setup/api", StringComparison.OrdinalIgnoreCase))
                {
                    if (SpokesRequestClassifier.IsApiOrNonHtmlRequest(context))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        context.Response.Headers.CacheControl = "no-store";
                        var payload = SpokesResult.Failure("Server initial setup is already complete.", "SETUP_ALREADY_COMPLETE");
                        await JsonSerializer.SerializeAsync(context.Response.Body, payload, SetupErrorJsonOptions, context.RequestAborted);
                        return;
                    }

                    context.Response.Redirect("/");
                    return;
                }
            }
            else if (HttpMethods.IsGet(context.Request.Method) &&
                     SpokesRequestClassifier.IsHtmlPageNavigation(context) &&
                     !SpokesRequestClassifier.IsStaticSsrRoute(requestPath) &&
                     !SpokesRequestClassifier.IsExternalShareRoute(requestPath) &&
                     !requestPath.StartsWithSegments("/sso", StringComparison.OrdinalIgnoreCase) &&
                     !requestPath.StartsWithSegments("/signin-oidc", StringComparison.OrdinalIgnoreCase) &&
                     !requestPath.StartsWithSegments("/logout", StringComparison.OrdinalIgnoreCase) &&
                     AuthRecoveryDiagnostics.IsHttpsTransportMismatch(context, sysConfig))
            {
                var requestedPath = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
                var safeReturnUrl = RedirectHelper.GetSafeRedirectUrl(requestedPath, context, "/");
                var recoveryUrl = AuthRecoveryDiagnostics.BuildSessionExpiredUrl(AuthRecoveryDiagnostics.ReasonHttpRequired, safeReturnUrl);
                context.Response.Redirect(recoveryUrl);
                return;
            }

            await next(context);
        });
    }

    /// <summary>
    /// Checks for server-side session revocation marked by OnValidatePrincipal and handles redirect/401.
    /// </summary>
    public static IApplicationBuilder UseSpokesSessionRevocation(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.Items.TryGetValue("Spokes.AuthRedirect", out var redirectObj) &&
                redirectObj is string redirectTarget &&
                !string.IsNullOrEmpty(redirectTarget))
            {
                if (context.Response.StatusCode != StatusCodes.Status302Found)
                {
                    context.Response.Redirect(redirectTarget);
                }
                return;
            }

            var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";

            if (path.StartsWith("/spokesapi/auth/force-logout") ||
                path == "/logout" ||
                path == "/sso/mobile-logout-post" ||
                path == "/sso/mobile-logout-complete")
            {
                await next();
                return;
            }

            var authResult = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult ?? await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            bool isRevoked = (context.Items.TryGetValue("Spokes.SessionRevoked", out var revObj) && revObj is true) ||
                             authResult?.Properties?.GetParameter<bool>("IsRevoked") == true;
            if (isRevoked)
            {
                VaultCookieProtector.DeleteRefreshCookie(context);
                VaultCookieProtector.DeleteVaultCookie(context.Response);

                if (SpokesRequestClassifier.IsHtmlPageNavigation(context) && HttpMethods.IsGet(context.Request.Method))
                {
                    var sessionId = authResult?.Principal?.FindFirst("SessionId")?.Value;
                    var revokedSession = !string.IsNullOrEmpty(sessionId)
                        ? context.RequestServices.GetService<DeviceSessionRepository>()?.GetById(sessionId)
                        : null;
                    bool isNonOidcSession = revokedSession != null &&
                        !string.IsNullOrWhiteSpace(revokedSession.AuthProvider) &&
                        !string.Equals(revokedSession.AuthProvider, "oidc", StringComparison.OrdinalIgnoreCase);

                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    if (isNonOidcSession)
                    {
                        context.Response.Redirect("/authentication/login");
                        return;
                    }

                    var redirectUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
                    try
                    {
                        await context.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = redirectUrl });
                    }
                    catch (Exception ex)
                    {
                        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("SpokesSessionRevocation");
                        logger?.LogWarning(ex, "OIDC signout fallback during session revocation");
                        context.Response.Redirect("/authentication/login");
                    }
                    return;
                }
                else
                {
                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    context.Response.StatusCode = 401;
                    return;
                }
            }

            if (context.Items.TryGetValue("Spokes.SessionRejected", out var rejObj) && rejObj is true)
            {
                context.Response.StatusCode = 401;
                return;
            }
            await next();
        });
    }

    /// <summary>
    /// Intercepts mobile native splash cold starts and auto-reopens drafted chat channels.
    /// </summary>
    public static IApplicationBuilder UseSpokesMobileInterceptors(this IApplicationBuilder app)
    {
        // 1. Mobile PWA / Native Splash Screen Interceptor
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            var pathValue = path.Value ?? string.Empty;

            if (HttpMethods.IsGet(context.Request.Method) &&
                SpokesRequestClassifier.IsHtmlPageNavigation(context) &&
                !SpokesRequestClassifier.IsStaticSsrRoute(path) &&
                !SpokesRequestClassifier.IsExternalShareRoute(path) &&
                !path.StartsWithSegments("/setup", StringComparison.OrdinalIgnoreCase) &&
                !RedirectHelper.IsRestrictedAuthPath(pathValue) &&
                !path.StartsWithSegments("/sso", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/login", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/signup", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/forget", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/callback", StringComparison.OrdinalIgnoreCase))
            {
                bool isCapacitor = IsMobileOrCapacitorRequest(context);
                bool isAuthenticated = context.User.Identity?.IsAuthenticated == true;

                if (isCapacitor && !isAuthenticated)
                {
                    var cssVersion = AssetExtensions.GetAssetVersion("css/mobile-shell.css");
                    var scriptVersion = AssetExtensions.GetAssetVersion("js/spokes-mobile-bootstrap.js");
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.WriteAsync($@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no, viewport-fit=cover'>
    <link rel='stylesheet' href='/css/mobile-shell.css?v={cssVersion}' />
</head>
<body class='spokes-mobile-shell spokes-mobile-bootstrap-body' data-spokes-bootstrap-action='/sso/login/mobile-bootstrap'>
    <div class='spokes-boot-spinner'></div>
    <script src='/js/spokes-mobile-bootstrap.js?v={scriptVersion}'></script>
</body>
</html>");
                    return;
                }
            }

            await next();
        });

        return app;
    }

    private static bool IsMobileOrCapacitorRequest(HttpContext context) =>
        string.Equals(context.Request.Query["client"].ToString(), "mobile", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Headers.UserAgent.ToString().Contains("Capacitor", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reopens active chat draft for mobile clients on root navigation.
    /// </summary>
    public static IApplicationBuilder UseSpokesMobileDraftAutoReopen(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method) &&
                (context.Request.Path == "/" || context.Request.Path == "/chat" || string.IsNullOrEmpty(context.Request.Path.Value)))
            {
                if (IsMobileOrCapacitorRequest(context) && context.User.Identity?.IsAuthenticated == true)
                {
                    var userService = context.RequestServices.GetRequiredService<UserService>();
                    var employee = userService.GetEmployee(context.User);
                    if (employee != null)
                    {
                        var clientStateService = context.RequestServices.GetRequiredService<UserClientStateService>();
                        var draftChannelId = clientStateService.GetActiveDraftChannel(employee.Id);
                        if (!string.IsNullOrEmpty(draftChannelId))
                        {
                            clientStateService.MarkDraftAsAutoOpened(employee.Id, draftChannelId);
                            
                            var queryString = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
                            context.Response.Redirect($"/chat/{draftChannelId}{queryString}");
                            return;
                        }
                    }
                }
            }

            await next();
        });
    }

    /// <summary>
    /// Handles Casdoor RP-initiated logout callback redirects when state parameter is dropped.
    /// </summary>
    public static IApplicationBuilder UseSpokesCasdoorSignoutCallbackRedirect(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/signout-callback-oidc")
            {
                context.Response.Redirect("/");
                return;
            }
            await next();
        });
    }

    /// <summary>
    /// Configures ASP.NET Core RequestLocalization with standard culture providers
    /// and a fallback provider checking authenticated user's Employee.PreferredLanguage.
    /// </summary>
    public static IApplicationBuilder UseSpokesLocalization(this IApplicationBuilder app)
    {
        var supportedUICultures = Spokes_Server.Core.Services.UI.SpokesLanguages.GetSupportedUICultures();

        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(culture: "en-US", uiCulture: "en-US"),
            SupportedCultures = new[] { new CultureInfo("en-US") },
            SupportedUICultures = supportedUICultures
        };

        // User preference fallback provider:
        // If cookie is absent on a new device, read Employee.PreferredLanguage from DB
        options.RequestCultureProviders.Insert(2, new CustomRequestCultureProvider(context =>
        {
            if (context.User.Identity?.IsAuthenticated == true)
            {
                var userService = context.RequestServices.GetService<UserService>();
                var employee = userService?.GetEmployee(context.User);
                if (employee != null && !string.IsNullOrWhiteSpace(employee.PreferredLanguage))
                {
                    return Task.FromResult<ProviderCultureResult?>(
                        new ProviderCultureResult(culture: "en-US", uiCulture: employee.PreferredLanguage));
                }
            }
            return Task.FromResult<ProviderCultureResult?>(null);
        }));

        app.UseRequestLocalization(options);

        // Apply Company DateFormat to incoming requests and thread culture
        app.Use(async (context, next) =>
        {
            var companyProfiles = context.RequestServices.GetService<CompanyProfileRepository>();
            var dateFormat = companyProfiles?.Get()?.DateFormat;
            CultureCircuitHandler.ApplyDateFormat(dateFormat);
            await next();
        });

        return app;
    }

    /// <summary>
    /// In Business Edition, if an authenticated user navigates directly to "/" via HTTP GET
    /// and has a custom LandingPage configured, redirects them immediately (HTTP 302)
    /// to avoid loading the Home dashboard and redirecting.
    /// </summary>
    public static IApplicationBuilder UseSpokesLandingPageRedirect(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/" && HttpMethods.IsGet(context.Request.Method))
            {
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    var companyProfiles = context.RequestServices.GetService<CompanyProfileRepository>();
                    var userService = context.RequestServices.GetService<UserService>();
                    var employee = userService?.GetEmployee(context.User);
                    var target = RedirectHelper.ResolveEmployeeLandingPage(employee, companyProfiles?.Get()?.Edition);
                    if (target != null)
                    {
                        context.Response.Redirect(target);
                        return;
                    }
                }
            }
            await next();
        });
    }

    /// <summary>
    /// Hydrates the isolated <c>ExternalShare</c> principal ONLY on <c>/s/app/*</c> and <c>/_blazor</c>
    /// when a <c>Spokes_Share_Session</c> cookie is present.
    /// On <c>/s/app/*</c> and on <c>/_blazor?extshare=1</c>, explicitly prefers <c>ExternalShare</c>
    /// even if the same browser also holds a member <c>Spokes_Session_v3</c> cookie, while keeping
    /// standard member tabs strictly on <c>Smart</c>.
    /// </summary>
    public static IApplicationBuilder UseSpokesExternalShareBlazorHydration(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            bool isExternalAppRoute = SpokesRequestClassifier.IsExternalShareAppRoute(path);
            bool isBlazorTransport = path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase);

            if ((isExternalAppRoute || isBlazorTransport) &&
                context.Request.Cookies.ContainsKey(ExternalShareAuthConstants.CookieName))
            {
                bool explicitGuestCircuit =
                    isExternalAppRoute ||
                    string.Equals(context.Request.Query["extshare"].ToString(), "1", StringComparison.Ordinal);

                if (explicitGuestCircuit || context.User?.Identity?.IsAuthenticated != true)
                {
                    var result = await context.AuthenticateAsync(ExternalShareAuthConstants.SchemeName);
                    if (result.Succeeded && result.Principal != null)
                    {
                        context.User = result.Principal;
                    }
                }
            }

            await next();
        });
    }
}
