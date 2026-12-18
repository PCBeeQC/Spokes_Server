using System;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Extensions;

namespace Spokes_Server.Core.Security;

public static class MobileSsoHelper
{
    /// <summary>
    /// Creates a minimal HTML page that performs a client-side redirect via window.location.replace().
    /// The targetUrl must already be encoded with JavaScriptEncoder.
    /// </summary>
    public static string CreateJsRedirectPage(string jsEncodedTargetUrl)
    {
        return $@"
            <!DOCTYPE html>
            <html>
            <head>
                <meta charset='utf-8' />
                <title>Redirecting...</title>
                <script>
                    window.location.replace('{jsEncodedTargetUrl}');
                </script>
            </head>
            <body></body>
            </html>
        ";
    }

    /// <summary>
    /// Creates a minimal HTML page that clears the mobile session cookies/preferences and redirects to the server base URL.
    /// </summary>
    public static string CreateMobileLocalLogoutPage(string serverBaseUrl)
    {
        var encodedBase = HtmlEncoder.Default.Encode(serverBaseUrl ?? "/");
        return CreateMobileShellPage(
            mode: "local-logout",
            extraBodyAttributes: $" data-spokes-server-base='{encodedBase}'",
            bodyContent: string.Empty,
            includeCapacitorInit: true);
    }

    public static string CreateMobileLogoutPage(HttpContext context, string reqId, string? configuredPublicUrl = null)
    {
        var serverBase = ServerUrlResolver.GetSafeServerBaseUrl(context, configuredPublicUrl);
        var escapedReqId = Uri.EscapeDataString(reqId ?? string.Empty);
        var logoutPostUrl = HtmlEncoder.Default.Encode($"{serverBase}/sso/mobile-logout-post?reqId={escapedReqId}");
        var postLogoutLoginUrl = HtmlEncoder.Default.Encode($"{serverBase}/sso/login/auto?client=mobile");

        return CreateMobileShellPage(
            mode: "idp-logout",
            extraBodyAttributes: $" data-spokes-logout-post-url='{logoutPostUrl}' data-spokes-post-logout-login-url='{postLogoutLoginUrl}'",
            bodyContent: "\n    <div class='spokes-mobile-shell-container'>\n        <h2>Signing out...</h2>\n        <div class=\"spokes-mobile-loader\"></div>\n    </div>",
            includeCapacitorInit: true);
    }

    /// <summary>
    /// Creates an auto-submitting HTML form page that redirects the browser to the federated IdP end-session endpoint.
    /// </summary>
    public static string CreateAutoSubmitLogoutFormPage(
        string? endSessionUrl,
        string? idTokenHint,
        string? postLogoutRedirectUri,
        string? state = null)
    {
        var idTokenHintInput = !string.IsNullOrEmpty(idTokenHint)
            ? $"\n        <input type='hidden' name='id_token_hint' value='{HtmlEncoder.Default.Encode(idTokenHint)}' />"
            : string.Empty;
        var stateInput = state != null
            ? $"\n        <input type='hidden' name='state' value='{HtmlEncoder.Default.Encode(state)}' />"
            : string.Empty;

        var bodyContent = $@"
    <div class='spokes-mobile-shell-container'>
        <div class='spokes-mobile-loader'></div>
        <p>Securely signing out...</p>
    </div>
    <form id='logoutForm' method='GET' action='{HtmlEncoder.Default.Encode(endSessionUrl ?? "")}'>{idTokenHintInput}
        <input type='hidden' name='post_logout_redirect_uri' value='{HtmlEncoder.Default.Encode(postLogoutRedirectUri ?? "")}' />{stateInput}
    </form>";

        return CreateMobileShellPage(
            mode: "auto-submit-logout",
            extraBodyAttributes: string.Empty,
            bodyContent: bodyContent,
            includeCapacitorInit: false,
            title: "Logging out...",
            viewportContent: "width=device-width, initial-scale=1, maximum-scale=1, user-scalable=0");
    }

    private static string CreateMobileShellPage(
        string mode,
        string extraBodyAttributes,
        string bodyContent,
        bool includeCapacitorInit,
        string? title = null,
        string viewportContent = "width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no")
    {
        var cssVersion = AssetExtensions.GetAssetVersion("css/mobile-shell.css");
        var ssoVersion = AssetExtensions.GetAssetVersion("js/spokes-mobile-sso.js");
        var titleTag = title != null ? $"\n    <title>{title}</title>" : string.Empty;
        var capTag = includeCapacitorInit
            ? $"\n    <script src='/js/capacitor-init.js?v={AssetExtensions.GetAssetVersion("js/capacitor-init.js")}'></script>"
            : string.Empty;

        return $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='{viewportContent}'>{titleTag}
    <link rel='stylesheet' href='/css/mobile-shell.css?v={cssVersion}' />{capTag}
    <script src='/js/spokes-mobile-sso.js?v={ssoVersion}'></script>
</head>
<body class='spokes-mobile-shell' data-spokes-mobile-mode='{mode}'{extraBodyAttributes}>{bodyContent}
</body>
</html>";
    }
}
