using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Resources;
using Spokes_Server.Tests;
using Xunit;

namespace Spokes_Server.Tests.Localization;

public class LocalizationTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly IStringLocalizer<AppResources> _loc;

    public LocalizationTests()
    {
        var services = new ServiceCollection();

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        services.AddSingleton<IConfiguration>(mockConfig.Object);

        services.AddLogging(builder => builder.AddConsole());
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();

        services.AddLocalization();

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();
        _loc = _serviceProvider.GetRequiredService<IStringLocalizer<AppResources>>();
    }

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    private void SetEdition(string? edition)
    {
        var profile = _db.CompanyProfile.Get();
        profile.Edition = edition!;
        _db.CompanyProfile.Save(profile);
    }

    [Fact]
    public void Localizer_ResolvesEnglishStrings_WhenCultureIsEnUS()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en-US");

            Assert.Equal("Save", _loc["Save"]);
            Assert.Equal("Cancel", _loc["Cancel"]);
            Assert.Equal("Delete", _loc["Delete"]);
            Assert.Equal("Language & Region", _loc["LanguageAndRegion"]);
            Assert.Equal("Select Language", _loc["SelectLanguage"]);
            Assert.Equal("Group", _loc["Group"]);
            Assert.Equal("Members", _loc["Members"]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void Localizer_ResolvesGermanStrings_WhenCultureIsDeDE()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

            Assert.Equal("Speichern", _loc["Save"]);
            Assert.Equal("Abbrechen", _loc["Cancel"]);
            Assert.Equal("Löschen", _loc["Delete"]);
            Assert.Equal("Sprache & Region", _loc["LanguageAndRegion"]);
            Assert.Equal("Sprache auswählen", _loc["SelectLanguage"]);
            Assert.Equal("Mitglieder", _loc["Members"]);
            Assert.Equal("Gruppe", _loc["Group"]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void Localizer_FallsBackToNeutralGerman_WhenCultureIsRegionalGerman()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de-AT"); // Austrian German falls back to de

            Assert.Equal("Speichern", _loc["Save"]);
            Assert.Equal("Abbrechen", _loc["Cancel"]);
            Assert.Equal("Löschen", _loc["Delete"]);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void Localizer_ReturnsKey_WhenStringNotFound()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

            const string unknownKey = "NonExistentKey_XYZ_123";
            var localized = _loc[unknownKey];

            Assert.Equal(unknownKey, localized.Value);
            Assert.True(localized.ResourceNotFound);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void AppLabelService_WithActiveEditionLabelProvider_UsesProviderOverrides()
    {
        var mockRegistry = new Mock<Spokes_Server.Core.Modules.ISpokesModuleRegistry>();
        mockRegistry.Setup(r => r.IsModuleActive("business", It.IsAny<IServiceProvider>())).Returns(true);

        var mockProvider = new Mock<Spokes_Server.Core.Modules.IEditionLabelProvider>();
        mockProvider.SetupGet(p => p.ModuleId).Returns("business");
        mockProvider.SetupGet(p => p.Team).Returns("Team");
        mockProvider.SetupGet(p => p.Teams).Returns("Teams");
        mockProvider.SetupGet(p => p.Employee).Returns("Mitarbeiter");
        mockProvider.SetupGet(p => p.Employees).Returns("Mitarbeiter");
        mockProvider.SetupGet(p => p.Favorites).Returns("Favoriten");
        mockProvider.SetupGet(p => p.Company).Returns("Firma");
        mockProvider.SetupGet(p => p.Email).Returns("Geschäfts-E-Mail");

        var service = new AppLabelService(
            _db.CoreContext,
            _loc,
            [mockProvider.Object],
            mockRegistry.Object,
            _serviceProvider);

        Assert.Equal("Team", service.Team);
        Assert.Equal("Teams", service.Teams);
        Assert.Equal("Mitarbeiter", service.Employee);
        Assert.Equal("Mitarbeiter", service.Employees);
        Assert.Equal("Favoriten", service.Favorites);
        Assert.Equal("Firma", service.Company);
        Assert.Equal("Geschäfts-E-Mail", service.Email);
    }

    [Fact]
    public void AppLabelService_WithLocalizer_TranslatesFamilyLabels_InGerman()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            SetEdition("Family");

            var service = new AppLabelService(_db.CoreContext, _loc);

            Assert.Equal("Gruppe", service.Team);
            Assert.Equal("Gruppen", service.Teams);
            Assert.Equal("Mitglied", service.Employee);
            Assert.Equal("Mitglieder", service.Employees);
            Assert.Equal("Menü", service.Favorites);
            Assert.Equal("Server", service.Company);
            Assert.Equal("E-Mail", service.Email);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [Fact]
    public void CultureController_SetCulture_AppendsCultureCookieAndRedirects()
    {
        var controller = new CultureController();
        var httpContext = new DefaultHttpContext();
        var mockUrl = new Mock<IUrlHelper>();
        mockUrl.Setup(u => u.IsLocalUrl("/chat")).Returns(true);
        mockUrl.Setup(u => u.IsLocalUrl("https://malicious.example.com")).Returns(false);

        controller.Url = mockUrl.Object;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = controller.SetCulture("de-DE", "/chat");

        var localRedirect = Assert.IsType<LocalRedirectResult>(result);
        Assert.Equal("/chat", localRedirect.Url);

        var setCookieHeader = httpContext.Response.Headers["Set-Cookie"].ToString();
        Assert.Contains(CookieRequestCultureProvider.DefaultCookieName, setCookieHeader);
        Assert.Contains("c%3Den-US%7Cuic%3Dde-DE", setCookieHeader);
    }

    [Fact]
    public void CultureController_SetCulture_FallsBackToRoot_WhenRedirectUriIsExternalOrInvalid()
    {
        var controller = new CultureController();
        var httpContext = new DefaultHttpContext();
        var mockUrl = new Mock<IUrlHelper>();
        mockUrl.Setup(u => u.IsLocalUrl(It.IsAny<string>())).Returns(false);

        controller.Url = mockUrl.Object;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = controller.SetCulture("de-DE", "https://malicious.example.com");

        var localRedirect = Assert.IsType<LocalRedirectResult>(result);
        Assert.Equal("/", localRedirect.Url);
    }

    [Fact]
    public void DecoupledCulture_GuaranteesPeriodDecimal_WhileTranslatingUI()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUICulture = CultureInfo.CurrentUICulture;
        try
        {
            // Decoupled state: formatting culture is en-US (period decimal), UI culture is French/German
            CultureInfo.CurrentCulture = new CultureInfo("en-US");
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

            // Verify period decimal parsing works cleanly
            var parsed = decimal.Parse("12.50");
            Assert.Equal(12.50m, parsed);

            // Verify decimal formatting uses period
            Assert.Equal("12.50", 12.50m.ToString("F2"));

            // Verify UI string translates simultaneously
            Assert.Equal("Speichern", _loc["Save"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUICulture;
        }
    }

    private static string GetServerProjectDir() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));

    private static HashSet<string> ScanServerLocalizationKeys(string serverProjectDir)
    {
        var pattern = new System.Text.RegularExpressions.Regex(
            @"(?<![\w])(?:@?Loc|_loc|loc)\??\[""([^""]+)""\]",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ext in new[] { "*.razor", "*.cs" })
        {
            foreach (var file in Directory.EnumerateFiles(serverProjectDir, ext, SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/bin/") || normalized.Contains("/obj/") || normalized.Contains("/Resources/"))
                {
                    continue;
                }

                var content = File.ReadAllText(file);
                foreach (System.Text.RegularExpressions.Match match in pattern.Matches(content))
                {
                    var key = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        keys.Add(key);
                    }
                }
            }
        }

        return keys;
    }

    private static HashSet<string> LoadResxKeys(string resxPath)
    {
        var doc = System.Xml.Linq.XDocument.Load(resxPath);
        return doc.Root?
            .Elements("data")
            .Select(e => e.Attribute("name")?.Value)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal) ?? [];
    }

    [Fact]
    public void AppResources_EveryKeyIsReferencedInSpokesServer()
    {
        var serverDir = GetServerProjectDir();
        var masterResx = Path.Combine(serverDir, "Resources", "AppResources.resx");
        Assert.True(File.Exists(masterResx), $"AppResources.resx not found at {masterResx}");

        var resxKeys = LoadResxKeys(masterResx);
        var codeKeys = ScanServerLocalizationKeys(serverDir);

        var orphanedKeys = resxKeys.Except(codeKeys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        Assert.True(orphanedKeys.Count == 0,
            $"AppResources.resx contains {orphanedKeys.Count} key(s) not referenced in Spokes_Server (possible leak or orphan — run Extract-LocalizationKeys.ps1 -Prune):\n" +
            string.Join("\n", orphanedKeys.Take(30)));
    }

    [Fact]
    public void AppResources_EveryServerKeyExistsInMasterResx()
    {
        var serverDir = GetServerProjectDir();
        var masterResx = Path.Combine(serverDir, "Resources", "AppResources.resx");
        Assert.True(File.Exists(masterResx), $"AppResources.resx not found at {masterResx}");

        var resxKeys = LoadResxKeys(masterResx);
        var codeKeys = ScanServerLocalizationKeys(serverDir);

        var missingKeys = codeKeys.Except(resxKeys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        Assert.True(missingKeys.Count == 0,
            $"Spokes_Server references {missingKeys.Count} key(s) missing from AppResources.resx (run Extract-LocalizationKeys.ps1):\n" +
            string.Join("\n", missingKeys.Take(30)));
    }

    [Fact]
    public void AppResources_SatellitesContainNoOrphanedKeys()
    {
        var resourcesDir = Path.Combine(GetServerProjectDir(), "Resources");
        var masterKeys = LoadResxKeys(Path.Combine(resourcesDir, "AppResources.resx"));
        var satellites = Directory.GetFiles(resourcesDir, "AppResources.*.resx");
        Assert.NotEmpty(satellites);

        var orphans = new List<string>();
        foreach (var satFile in satellites)
        {
            var satKeys = LoadResxKeys(satFile);
            var extra = satKeys.Except(masterKeys, StringComparer.Ordinal).OrderBy(k => k).ToList();
            if (extra.Count > 0)
            {
                orphans.Add($"{Path.GetFileName(satFile)} ({extra.Count}): {string.Join(", ", extra.Take(10))}");
            }
        }

        Assert.True(orphans.Count == 0,
            "Satellite AppResources files contain keys missing from AppResources.resx (run Extract-LocalizationKeys.ps1 -PruneSatellitesOnly):\n" +
            string.Join("\n", orphans));
    }

    [Fact]
    public void AppResources_RetainsDynamicPermissionAndNotificationKeys()
    {
        // Defends against extractor regex regressions that would prune lowercase loc["..."] keys
        Assert.False(_loc["Full admin access to manage user access permissions, roles, and account activation."].ResourceNotFound);
        Assert.False(_loc["Allows using the {0} chat."].ResourceNotFound);
        Assert.False(_loc["Incoming Calls"].ResourceNotFound);
        Assert.False(_loc["Calendar Alerts"].ResourceNotFound);
        Assert.False(_loc["Upcoming event reminders and calendar notifications."].ResourceNotFound);
    }

    [Fact]
    public void ResourceFiles_HaveNoCaseInsensitiveDuplicateKeys()
    {
        var serverDir = Path.Combine(GetServerProjectDir(), "Resources");
        Assert.True(Directory.Exists(serverDir), $"Resources directory not found at {serverDir}");

        var resxFiles = Directory.GetFiles(serverDir, "*.resx");
        Assert.NotEmpty(resxFiles);

        var collisions = new List<string>();
        foreach (var file in resxFiles)
        {
            var doc = System.Xml.Linq.XDocument.Load(file);
            var duplicates = doc.Root?
                .Elements("data")
                .Select(e => e.Attribute("name")?.Value)
                .Where(name => !string.IsNullOrEmpty(name))
                .GroupBy(name => name!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => $"{Path.GetFileName(file)}: [{string.Join(", ", g)}]")
                .ToList();

            if (duplicates != null && duplicates.Count > 0)
            {
                collisions.AddRange(duplicates);
            }
        }

        Assert.True(collisions.Count == 0,
            "Found case-insensitive duplicate .resx keys (MSBuild ResGen MSB3568 silently drops duplicate keys at compile time):\n" +
            string.Join("\n", collisions));
    }

    [Fact]
    public void SpokesLanguages_AllConfiguredLanguagesHaveValidUniqueCultures()
    {
        Assert.Equal(18, SpokesLanguages.All.Count);
        Assert.Equal(
            SpokesLanguages.All.Count,
            SpokesLanguages.All.Select(l => l.CultureCode).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var resourceCodes = SpokesLanguages.All
            .Where(l => !string.IsNullOrEmpty(l.ResourceCode))
            .Select(l => l.ResourceCode!)
            .ToList();
        Assert.Equal(17, resourceCodes.Count);
        Assert.Equal(resourceCodes.Count, resourceCodes.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var lang in SpokesLanguages.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(lang.DisplayName));
            foreach (var code in lang.SupportedCultureCodes)
            {
                var ci = CultureInfo.GetCultureInfo(code);
                Assert.NotNull(ci);
            }
        }
    }

    [Fact]
    public void SpokesLanguages_GetAvailableOnlyExposesCompiledSatelliteLanguages()
    {
        var available = SpokesLanguages.GetAvailable();
        var availableCodes = available.Select(l => l.CultureCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // English, French, and German are compiled in-repo and must always be exposed
        Assert.Contains("en-US", availableCodes);
        Assert.Contains("fr-FR", availableCodes);
        Assert.Contains("de-DE", availableCodes);

        // SupportedUICultures must include both specific and neutral codes for available languages
        var uiCodes = SpokesLanguages.GetSupportedUICultures()
            .Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("en-US", uiCodes);
        Assert.Contains("en", uiCodes);
        Assert.Contains("fr-FR", uiCodes);
        Assert.Contains("fr", uiCodes);
        Assert.Contains("de-DE", uiCodes);
        Assert.Contains("de", uiCodes);
    }

    [Theory]
    [InlineData("en-US", "en-US")]
    [InlineData("fr", "fr-FR")]
    [InlineData("fr-CA", "fr-FR")]
    [InlineData("de-AT", "de-DE")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh", "zh-CN")]
    [InlineData("no", "nb-NO")]
    [InlineData("nb", "nb-NO")]
    [InlineData("pt-BR", "pt-PT")]
    [InlineData("es-MX", "es-ES")]
    [InlineData("sv", "sv-SE")]
    [InlineData("unknown-XX", "en-US")]
    [InlineData("", "en-US")]
    public void SpokesLanguages_NormalizeSelection_MapsRegionalAndNeutralAliases(string input, string expected)
    {
        var actual = SpokesLanguages.NormalizeSelection(input, SpokesLanguages.All);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BaseResxFiles_DoNotContainRawPascalCaseIdentifierValues()
    {
        var allowedProductNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "WebDAV", "GitHub", "UnifiedPush", "LiveKit", "MudBlazor", "QuickBooks",
            "PayPal", "Casdoor", "OpenID", "WhatsApp", "YouTube", "OneDrive",
            "Nextcloud", "SharePoint", "JavaScript", "TypeScript"
        };
        var pascalIdentifier = new System.Text.RegularExpressions.Regex(@"^[A-Z][a-z]+[A-Z][a-zA-Z]+$");

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        DirectoryInfo? repoRoot = null;
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Spokes_Server", "Resources", "AppResources.resx")))
            {
                repoRoot = current.Parent;
                break;
            }
            if (File.Exists(Path.Combine(current.FullName, "Spokes_Server", "Spokes_Server", "Resources", "AppResources.resx")))
            {
                repoRoot = current;
                break;
            }
            current = current.Parent;
        }
        Assert.NotNull(repoRoot);

        var resxFiles = new List<string>
        {
            Path.Combine(repoRoot!.FullName, "Spokes_Server", "Spokes_Server", "Resources", "AppResources.resx")
        };
        var bizResx = Path.Combine(repoRoot.FullName, "Spokes_Business", "Spokes_Business", "Resources", "BusinessResources.resx");
        if (File.Exists(bizResx))
        {
            resxFiles.Add(bizResx);
        }

        var offending = new List<string>();
        foreach (var path in resxFiles)
        {
            var doc = System.Xml.Linq.XDocument.Load(path);
            foreach (var data in doc.Root!.Elements("data"))
            {
                var name = data.Attribute("name")?.Value ?? string.Empty;
                var value = data.Element("value")?.Value ?? string.Empty;
                if (string.Equals(name, value, StringComparison.Ordinal) &&
                    pascalIdentifier.IsMatch(name) &&
                    !allowedProductNames.Contains(name))
                {
                    offending.Add($"{Path.GetFileName(path)}: {name}");
                }
            }
        }

        Assert.Empty(offending);
    }

    [Fact]
    public void MigratedSystemAndMediaStrings_ResolveInEnglishAndSatelliteCultures()
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            Assert.Equal("An unhandled error has occurred.", _loc["An unhandled error has occurred."].Value);
            Assert.Equal("Critical Storage Full", _loc["Critical Storage Full"].Value);
            Assert.Equal("Storage Warning", _loc["Storage Warning"].Value);
            Assert.Equal("Your browser does not support video playback.", _loc["Your browser does not support video playback."].Value);

            CultureInfo.CurrentUICulture = new CultureInfo("fr-FR");
            Assert.False(_loc["An unhandled error has occurred."].ResourceNotFound);
            Assert.NotEqual("An unhandled error has occurred.", _loc["An unhandled error has occurred."].Value);
            Assert.False(_loc["Your browser does not support video playback."].ResourceNotFound);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }
}
