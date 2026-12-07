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
        var cssVersion = AssetExtensions.GetAssetVersion("css/mobile-shell.css");
        var capVersion = AssetExtensions.GetAssetVersion("js/capacitor-init.js");
        var ssoVersion = AssetExtensions.GetAssetVersion("js/spokes-mobile-sso.js");
        return $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no'>
    <link rel='stylesheet' href='/css/mobile-shell.css?v={cssVersion}' />
    <script src='/js/capacitor-init.js?v={capVersion}'></script>
    <script src='/js/spokes-mobile-sso.js?v={ssoVersion}'></script>
</head>
<body class='spokes-mobile-shell' data-spokes-mobile-mode='local-logout' data-spokes-server-base='{encodedBase}'>
</body>
</html>";
    }

    public static string CreateMobileLogoutPage(HttpContext context, string reqId, string? configuredPublicUrl = null)
    {
        var serverBase = ServerUrlResolver.GetSafeServerBaseUrl(context, configuredPublicUrl);
        var escapedReqId = Uri.EscapeDataString(reqId ?? string.Empty);
        var logoutPostUrl = HtmlEncoder.Default.Encode($"{serverBase}/sso/mobile-logout-post?reqId={escapedReqId}");
        var postLogoutLoginUrl = HtmlEncoder.Default.Encode($"{serverBase}/sso/login/auto?client=mobile");
        var cssVersion = AssetExtensions.GetAssetVersion("css/mobile-shell.css");
        var capVersion = AssetExtensions.GetAssetVersion("js/capacitor-init.js");
        var ssoVersion = AssetExtensions.GetAssetVersion("js/spokes-mobile-sso.js");

        return $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no'>
    <link rel='stylesheet' href='/css/mobile-shell.css?v={cssVersion}' />
    <script src='/js/capacitor-init.js?v={capVersion}'></script>
    <script src='/js/spokes-mobile-sso.js?v={ssoVersion}'></script>
</head>
<body class='spokes-mobile-shell' data-spokes-mobile-mode='idp-logout' data-spokes-logout-post-url='{logoutPostUrl}' data-spokes-post-logout-login-url='{postLogoutLoginUrl}'>
    <div class='spokes-mobile-shell-container'>
        <h2>Signing out...</h2>
        <div class=""spokes-mobile-loader""></div>
    </div>
</body>
</html>";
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
        var stateInput = state != null
            ? $"\n        <input type='hidden' name='state' value='{HtmlEncoder.Default.Encode(state)}' />"
            : string.Empty;
        var cssVersion = AssetExtensions.GetAssetVersion("css/mobile-shell.css");
        var ssoVersion = AssetExtensions.GetAssetVersion("js/spokes-mobile-sso.js");

        return $@"<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1, maximum-scale=1, user-scalable=0'>
    <title>Logging out...</title>
    <link rel='stylesheet' href='/css/mobile-shell.css?v={cssVersion}' />
    <script src='/js/spokes-mobile-sso.js?v={ssoVersion}'></script>
</head>
<body class='spokes-mobile-shell' data-spokes-mobile-mode='auto-submit-logout'>
    <div class='spokes-mobile-shell-container'>
        <div class='spokes-mobile-loader'></div>
        <p>Securely signing out...</p>
    </div>
    <form id='logoutForm' method='GET' action='{HtmlEncoder.Default.Encode(endSessionUrl ?? "")}'>
        <input type='hidden' name='id_token_hint' value='{HtmlEncoder.Default.Encode(idTokenHint ?? "")}' />
        <input type='hidden' name='post_logout_redirect_uri' value='{HtmlEncoder.Default.Encode(postLogoutRedirectUri ?? "")}' />{stateInput}
    </form>
</body>
</html>";
    }
}
