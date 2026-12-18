using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Security;

namespace Spokes_Server.Core.Services.Identity;

public class CasdoorConnectionCredentials
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:8000";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
}

public class CasdoorApplicationBrandingRequest
{
    public CasdoorConnectionCredentials Credentials { get; set; } = new();
    public string CompanyName { get; set; } = "";
    public string LogoUrl { get; set; } = "";
    public string FaviconUrl { get; set; } = "";
    public string ServerPublicUrl { get; set; } = "";
}

public class CasdoorApiClient
{
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ILogger<CasdoorApiClient>? _logger;

    public CasdoorApiClient(IHttpClientFactory? httpClientFactory = null, ILogger<CasdoorApiClient>? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<bool> UpdateApplicationBrandingAsync(
        CasdoorApplicationBrandingRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        try
        {
            var parsedPublicUrl = ServerUrlResolver.TryParseHttpAuthorityUri(request.ServerPublicUrl);
            if (parsedPublicUrl == null || request.ServerPublicUrl.IndexOfAny(['\r', '\n']) >= 0)
            {
                _logger?.LogWarning("[CasdoorApiClient] Refusing branding sync with invalid ServerPublicUrl.");
                return false;
            }
            var safePublicBaseUrl = parsedPublicUrl.GetLeftPart(UriPartial.Authority).TrimEnd('/');

            using var http = _httpClientFactory != null
                ? _httpClientFactory.CreateClient("Casdoor")
                : new HttpClient();

            http.BaseAddress = new Uri(request.Credentials.BaseUrl);

            var clientId = request.Credentials.ClientId;
            var clientSecret = request.Credentials.ClientSecret;
            var basicToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));

            using var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/get-application?id=admin/spokes");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicToken);
            var getRes = await http.SendAsync(getReq, cancellationToken);
            if (!getRes.IsSuccessStatusCode)
            {
                _logger?.LogWarning("[CasdoorApiClient] Failed to get application: HTTP {StatusCode}", getRes.StatusCode);
                return false;
            }

            var jsonStr = await getRes.Content.ReadAsStringAsync(cancellationToken);
            var root = JsonNode.Parse(jsonStr);
            var data = root?["data"];
            if (data == null)
            {
                _logger?.LogWarning("[CasdoorApiClient] No data payload found in Casdoor get-application response");
                return false;
            }

            data["displayName"] = request.CompanyName;
            data["logo"] = request.LogoUrl;
            data["favicon"] = request.FaviconUrl;

            var signinRedirectUri = safePublicBaseUrl + "/signin-oidc";
            var signoutRedirectUri = safePublicBaseUrl + "/signout-callback-oidc";
            var mobileLogoutRedirectUri = safePublicBaseUrl + "/sso/mobile-logout-complete";
            data["redirectUris"] = new JsonArray { signinRedirectUri, signoutRedirectUri, mobileLogoutRedirectUri, "spokes://auth-callback" };

            data["clientId"] = clientId;
            data["clientSecret"] = clientSecret;

            using var postReq = new HttpRequestMessage(HttpMethod.Post, "/api/update-application?id=admin/spokes")
            {
                Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json")
            };
            postReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicToken);
            var postRes = await http.SendAsync(postReq, cancellationToken);
            return postRes.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[CasdoorApiClient] Exception while updating Casdoor application branding");
            return false;
        }
    }
}
