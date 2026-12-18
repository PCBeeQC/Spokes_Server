using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;

namespace Spokes_Server.Core.Security;

public class IntegrationBotAuthOptions : AuthenticationSchemeOptions { }

/// <summary>
/// Physically isolated ASP.NET Core authentication handler for Bot API tokens (Matrix C-S &amp; Native Bot API).
/// Registered strictly outside the default <c>"Smart"</c> scheme and never emits an <c>"EmployeeId"</c> claim,
/// guaranteeing fail-closed isolation from all internal human <c>[Authorize]</c> pages and APIs.
/// </summary>
public class IntegrationBotAuthHandler : AuthenticationHandler<IntegrationBotAuthOptions>
{
    public IntegrationBotAuthHandler(
        IOptionsMonitor<IntegrationBotAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var rawToken = ExtractRawToken(Request);
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var profileRepo = Context.RequestServices.GetRequiredService<CompanyProfileRepository>();
        var integrationsConfig = profileRepo.Get().Integrations;
        if (!integrationsConfig.Enabled)
        {
            return Task.FromResult(AuthenticateResult.Fail("Bots and integrations are disabled on this server."));
        }

        var botRepo = Context.RequestServices.GetRequiredService<BotIntegrationRepository>();
        var tokenHash = ComputeTokenHash(rawToken);
        var bot = botRepo.GetByTokenHash(tokenHash);
        if (bot == null || !bot.IsEnabled)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid or disabled bot token."));
        }

        // Throttled LastSeenAt update (every 5 minutes) to avoid disk churn and SSE revocation noise
        var now = DateTime.UtcNow;
        if (!bot.LastSeenAt.HasValue || (now - bot.LastSeenAt.Value).TotalMinutes >= 5)
        {
            bot.LastSeenAt = now;
            botRepo.SaveWithoutNotify(bot);
        }

        Context.Items[IntegrationAuthConstants.ItemBotTokenHash] = tokenHash;

        var claims = new List<Claim>
        {
            new(IntegrationAuthConstants.ClaimBotId, bot.Id),
            new(IntegrationAuthConstants.ClaimBotHandle, bot.Handle),
            new(ClaimTypes.Name, bot.DisplayName)
        };

        if (bot.Scopes != null)
        {
            foreach (var scope in bot.Scopes)
            {
                if (!string.IsNullOrWhiteSpace(scope))
                {
                    claims.Add(new Claim(IntegrationAuthConstants.ClaimBotScope, scope));
                }
            }
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.ContentType = "application/json";

        var path = Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/_matrix", StringComparison.OrdinalIgnoreCase))
        {
            await Response.WriteAsync("{\"errcode\":\"M_UNKNOWN_TOKEN\",\"error\":\"Invalid or missing bot access token.\"}");
            return;
        }

        await Response.WriteAsync("{\"error\":\"Invalid or missing bot bearer token.\",\"code\":\"UNAUTHORIZED\"}");
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.ContentType = "application/json";

        var path = Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/_matrix", StringComparison.OrdinalIgnoreCase))
        {
            await Response.WriteAsync("{\"errcode\":\"M_FORBIDDEN\",\"error\":\"Bot does not have permission for this action.\"}");
            return;
        }

        await Response.WriteAsync("{\"error\":\"Bot does not have permission for this action.\",\"code\":\"FORBIDDEN\"}");
    }

    public static string? ExtractRawToken(HttpRequest request)
    {
        var authHeader = request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return authHeader["Bearer ".Length..].Trim();
        }

        // Legacy Matrix clients occasionally supply ?access_token=... on /_matrix routes
        if (request.Path.StartsWithSegments("/_matrix", StringComparison.OrdinalIgnoreCase) &&
            request.Query.TryGetValue("access_token", out var queryToken))
        {
            var token = queryToken.FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token;
            }
        }

        return null;
    }

    public static string ComputeTokenHash(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
