using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Core.Extensions;
using Xunit;

namespace Spokes_Server.Tests.Core.Extensions;

public class AssetExtensionsTests
{
    [Fact]
    public void AppVersion_IsNotNullOrEmpty()
    {
        // Assert
        Assert.False(string.IsNullOrWhiteSpace(AssetExtensions.AppVersion));
    }

    [Fact]
    public void Bypassed_WithDynamicDictionaryIndexer_ResolvesUrlAndAppendsVersion()
    {
        // Arrange
        var assets = new Dictionary<string, string>
        {
            ["scripts/main.razor.js"] = "scripts/main.razor.fingerprinted.js"
        };
        var path = "scripts/main.razor.js";

        // Act
        var result = assets.Bypassed(path);

        // Assert
        Assert.Equal($"scripts/main.razor.fingerprinted.js?v={AssetExtensions.AppVersion}", result);
    }

    [Fact]
    public void Bypassed_WhenIndexerThrowsOrNotFound_UsesRawPathWithAppVersion()
    {
        // Arrange
        var plainObject = new object();
        var path = "scripts/plain.js";

        // Act
        var result = plainObject.Bypassed(path);

        // Assert
        Assert.Equal($"scripts/plain.js?v={AssetExtensions.AppVersion}", result);
    }

    [Fact]
    public void Bypassed_WhenKeyNotFoundInDictionary_UsesRawPathWithAppVersion()
    {
        // Arrange
        var assets = new Dictionary<string, string>();
        var path = "scripts/missing.js";

        // Act
        var result = assets.Bypassed(path);

        // Assert
        Assert.Equal($"scripts/missing.js?v={AssetExtensions.AppVersion}", result);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Bypassed_WhenResolvedUrlIsNullOrEmpty_UsesRawPathWithAppVersion(string? resolvedValue)
    {
        // Arrange
        var assets = new Dictionary<string, string?>
        {
            ["scripts/empty.js"] = resolvedValue
        };
        var path = "scripts/empty.js";

        // Act
        var result = assets.Bypassed(path);

        // Assert
        Assert.Equal($"scripts/empty.js?v={AssetExtensions.AppVersion}", result);
    }

    [Fact]
    public void Bypassed_WhenIndexerReturnsNonString_UsesRawPathWithAppVersion()
    {
        // Arrange
        var assets = new Dictionary<string, object>
        {
            ["scripts/number.js"] = 12345
        };
        var path = "scripts/number.js";

        // Act
        var result = assets.Bypassed(path);

        // Assert
        Assert.Equal($"scripts/number.js?v={AssetExtensions.AppVersion}", result);
    }

    [Theory]
    [InlineData("./js/voiceInterop.js")]
    [InlineData("./js/voicePip.js")]
    [InlineData("./js/mediaZoomGesture.js")]
    [InlineData("./Components/Dialogs/Common/MediaViewerDialog.razor.js")]
    public void ResolveModulePath_AppendsContentHashForProjectAssets_AndLeavesSyntheticTestPathsUnchanged(string assetPath)
    {
        var resolved = AssetExtensions.ResolveModulePath(assetPath);
        Assert.StartsWith($"{assetPath}?v=", resolved);

        var hashPart = resolved.Substring($"{assetPath}?v=".Length);
        Assert.False(string.IsNullOrWhiteSpace(hashPart));
        Assert.NotEqual(AssetExtensions.AppVersion, hashPart);

        // Synthetic test paths not on disk are left unchanged for unit test mocks
        Assert.Equal("./testModule.js", AssetExtensions.ResolveModulePath("./testModule.js"));
    }

    [Fact]
    public void BuildImportMapJson_IncludesAllWwwrootJsAndCollocatedRazorJsModulesWithContentHashes()
    {
        var json = AssetExtensions.BuildImportMapJson();
        Assert.False(string.IsNullOrWhiteSpace(json));

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("imports", out var imports));

        string[] expectedSpecifiers =
        [
            "./js/voiceInterop.js",
            "/js/voiceInterop.js",
            "./js/voicePip.js",
            "/js/voicePip.js",
            "./js/mediaZoomGesture.js",
            "/js/mediaZoomGesture.js",
            "./js/noiseSuppressionManager.js",
            "./js/customRNNoiseProcessor.js",
            "./js/voiceCaptureConditioner.js",
            "/js/voiceLevelerWorklet.js",
            "/lib/noise-suppression/deepfilternet-processor.js",
            "/lib/noise-suppression/rnnoise-processor.js",
            "./Components/Dialogs/Common/MediaViewerDialog.razor.js",
            "./Components/Pages/Chat/Chat.razor.js",
            "./Components/Shared/GlobalVoiceBar.razor.js"
        ];

        foreach (var spec in expectedSpecifiers)
        {
            Assert.True(imports.TryGetProperty(spec, out var targetEl), $"Expected '{spec}' in importmap.");
            var target = targetEl.GetString();
            Assert.False(string.IsNullOrWhiteSpace(target));
            Assert.Contains("?v=", target);
        }

        string[] excludedClassicScripts =
        [
            "./js/spokes-boot.js",
            "/js/spokes-boot.js",
            "./js/spokes-app.js",
            "./js/spokesbridge.js",
            "./js/mediaLoader.js",
            "./service-worker.js",
            "./lib/quill/quill.js",
            "./lib/cropperjs/cropper.min.js",
            "./lib/livekit/livekit-client.umd.min.js",
            "./lib/noise-suppression/generated/rnnoise-sync.js"
        ];

        foreach (var spec in excludedClassicScripts)
        {
            Assert.False(imports.TryGetProperty(spec, out _), $"Did not expect classic/UMD script '{spec}' in scoped importmap.");
        }
    }

    [Theory]
    [InlineData("_content/Sample.Module/Components/Pages/Demo/Viewer.razor.js", true)]
    [InlineData("_content/Sample.Module/Components/Shared/Panel.razor.js", true)]
    [InlineData("_content/MudBlazor/MudBlazor.min.js", false)]
    [InlineData("_content/Sample.Module/lib/editor/editor.min.js", false)]
    [InlineData("_content/Sample.Module/js/classic-helper.js", false)]
    [InlineData("_content/Components/Viewer.razor.js", false)]
    public void IsImportMapEligible_AllowsRclColocatedRazorJs_AndExcludesThirdPartyOrClassicContentScripts(
        string assetPath,
        bool expectedEligible)
    {
        Assert.Equal(expectedEligible, AssetExtensions.IsImportMapEligible(assetPath));
    }

    [Fact]
    public void IsCurrentContentVersion_ValidatesExactContentHash_AndRejectsMissingOrStaleTokens()
    {
        const string razorJsPath = "/Components/Pages/Chat/Chat.razor.js";
        var currentVersion = AssetExtensions.GetAssetVersion(razorJsPath);

        Assert.NotEqual(AssetExtensions.AppVersion, currentVersion);
        Assert.True(AssetExtensions.IsCurrentContentVersion(razorJsPath, currentVersion));
        Assert.False(AssetExtensions.IsCurrentContentVersion(razorJsPath, null));
        Assert.False(AssetExtensions.IsCurrentContentVersion(razorJsPath, ""));
        Assert.False(AssetExtensions.IsCurrentContentVersion(razorJsPath, "stale000000000"));
        Assert.False(AssetExtensions.IsCurrentContentVersion("/Components/Pages/Chat/NonExistent.razor.js", currentVersion));
    }

    [Theory]
    [InlineData(true, StatusCodes.Status200OK, "public, max-age=31536000, immutable, no-transform")]
    [InlineData(false, StatusCodes.Status200OK, "no-cache, no-store, must-revalidate, no-transform")]
    [InlineData(true, StatusCodes.Status404NotFound, "no-cache, no-store, must-revalidate, no-transform")]
    public async Task UseSpokesResponseHeaders_RazorJs_CachesImmutablyOnlyForCurrent200ContentHash(
        bool useCurrentVersion,
        int statusCode,
        string expectedCacheControl)
    {
        const string razorJsPath = "/Components/Pages/Chat/Chat.razor.js";
        var version = useCurrentVersion ? AssetExtensions.GetAssetVersion(razorJsPath) : "stale_old_hash";

        var responseFeature = new TestStartingHttpResponseFeature();
        var services = new ServiceCollection().BuildServiceProvider();
        var appBuilder = new ApplicationBuilder(services);
        appBuilder.UseSpokesResponseHeaders();
        appBuilder.Run(async ctx =>
        {
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "text/javascript";
            await responseFeature.FireOnStartingAsync();
        });

        var pipeline = appBuilder.Build();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Request.Path = razorJsPath;
        context.Request.QueryString = new QueryString($"?v={version}");

        await pipeline(context);

        Assert.Equal(expectedCacheControl, context.Response.Headers["Cache-Control"].ToString());
        if (expectedCacheControl.Contains("immutable"))
        {
            Assert.False(context.Response.Headers.ContainsKey("Pragma"));
            Assert.False(context.Response.Headers.ContainsKey("Expires"));
        }
        else
        {
            Assert.Equal("no-cache", context.Response.Headers["Pragma"].ToString());
            Assert.Equal("-1", context.Response.Headers["Expires"].ToString());
        }
    }

    private sealed class TestStartingHttpResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];
        private bool _hasStarted;

        public int StatusCode { get; set; } = StatusCodes.Status200OK;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public System.IO.Stream Body { get; set; } = new System.IO.MemoryStream();
        public bool HasStarted => _hasStarted;

        public void OnStarting(Func<object, Task> callback, object state) => _onStarting.Add((callback, state));
        public void OnCompleted(Func<object, Task> callback, object state) { }

        public async Task FireOnStartingAsync()
        {
            if (_hasStarted) return;
            _hasStarted = true;
            for (int i = _onStarting.Count - 1; i >= 0; i--)
            {
                await _onStarting[i].Callback(_onStarting[i].State);
            }
        }
    }
}
