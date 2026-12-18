using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Pages.Admin.Features;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Admin.Features;

public class LoginIdentitySettingsSectionTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly Employee _admin;

    public LoginIdentitySettingsSectionTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_LoginIdentity_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _testDataDir,
                ["DatabasePath"] = _testDataDir,
                ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
            })
            .Build();
        Services.AddSingleton<IConfiguration>(config);

        Services.AddSingleton<EncryptionService>();
        Services.AddSpokesDatabase();
        Services.AddSingleton<LicenseValidationService>();
        Services.AddSingleton<SpokesRelayClient>();
        Services.AddSingleton<RelayInviteService>();
        Services.AddSingleton<RelayTrialTicketService>();
        Services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory());
        Services.AddSingleton<SocialAuthChallengeService>();
        Services.AddSingleton<SocialAuthService>();

        var siloJoinMock = new Mock<ISiloJoinService>();
        siloJoinMock.Setup(s => s.GetServerWideInviteLinks(It.IsAny<string>())).Returns([]);
        Services.AddSingleton(siloJoinMock.Object);

        _admin = new Employee
        {
            Id = "emp-admin",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            IsAdmin = true
        };

        var authStateProvider = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        Services.AddSingleton<UserService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            var userServiceMock = new Mock<UserService>(authStateProvider.Object, db.HrContext, db.CoreContext, null, null);
            userServiceMock.Setup(u => u.GetEmployeeAsync()).ReturnsAsync(_admin);
            return userServiceMock.Object;
        });

        _db = Services.GetRequiredService<Database>();
        _db.Initialize();
        _db.Employees.Save(_admin);
    }

    [Theory]
    [InlineData(SocialAuthGateMode.Open, false, false)]
    [InlineData(SocialAuthGateMode.CodeRequired, true, true)]
    [InlineData(SocialAuthGateMode.InviteLinkRequired, false, false)]
    [InlineData(SocialAuthGateMode.InviteLinkOrCode, true, false)]
    public void GateMode_DisablesUnusedAccessCodes_KeepsServerInvitesAlwaysEnabled_AndTogglesOptionalUnlockCode(
        SocialAuthGateMode mode,
        bool expectCodeEnabled,
        bool expectCodeRequiredInfoNote)
    {
        var existingInvite = new SiloInviteLink
        {
            Id = "inv-existing-1",
            Label = "Holiday Guests",
            TokenHash = "hash",
            EncryptedRawToken = "tok-1",
            CreatedAtUtc = DateTime.UtcNow
        };
        var siloJoinMock = Mock.Get(Services.GetRequiredService<ISiloJoinService>());
        siloJoinMock.Setup(s => s.GetServerWideInviteLinks(It.IsAny<string>())).Returns([existingInvite]);
        siloJoinMock.Setup(s => s.TryDecryptRawToken(existingInvite)).Returns("tok-1");

        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = mode;

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        var codeField = cut.FindComponents<MudTextField<string>>()
            .Single(tf => string.Equals(tf.Instance.Label, "Sign-In Passcode", StringComparison.Ordinal));
        Assert.Equal(!expectCodeEnabled, codeField.Instance.Disabled);

        // Server-wide invite creation is always enabled regardless of GateMode (and has no redundant unlock-code field)
        var inviteCreator = cut.FindComponent<Spokes_Server.Components.Shared.InviteLinkCreatorCard>();
        var inviteFields = inviteCreator.FindComponents<MudTextField<string>>();
        var inviteLabelField = inviteFields.Single(tf => string.Equals(tf.Instance.Label, "Label (optional)", StringComparison.Ordinal));
        Assert.False(inviteLabelField.Instance.Disabled);
        Assert.DoesNotContain(inviteFields, tf => string.Equals(tf.Instance.Label, "Optional Unlock Code", StringComparison.Ordinal));

        var generateInviteBtn = cut.FindComponents<MudButton>()
            .Single(b => b.Markup.Contains("Generate Server Invite", StringComparison.Ordinal));
        Assert.False(generateInviteBtn.Instance.Disabled);

        // Existing active invite link copy, QR, and revoke actions all remain enabled
        Assert.Contains("Holiday Guests", cut.Markup, StringComparison.Ordinal);
        var copyLinkBtn = cut.FindComponents<MudButton>()
            .Single(b => b.Markup.Contains("Copy Link", StringComparison.Ordinal));
        Assert.False(copyLinkBtn.Instance.Disabled);
        var qrBtn = cut.Find("button[title='Show QR Code']");
        Assert.False(qrBtn.HasAttribute("disabled"));
        var revokeBtn = cut.Find("button[title='Revoke Link']");
        Assert.False(revokeBtn.HasAttribute("disabled"));

        // Informational note appears only when GateMode is CodeRequired
        var decodedMarkup = WebUtility.HtmlDecode(cut.Markup);
        Assert.Equal(
            expectCodeRequiredInfoNote,
            decodedMarkup.Contains("Social Login Visibility Gate is set to Sign-In Passcode Required.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RevokedServerInviteLink_ShowsDeleteForeverButtonAndInvokesDeleteInviteLink()
    {
        var revokedInvite = new SiloInviteLink
        {
            Id = "srv-inv-revoked-1",
            Label = "Old Holiday Link",
            TokenHash = "hash-old",
            EncryptedRawToken = "tok-old",
            IsRevoked = true
        };
        var siloJoinMock = Mock.Get(Services.GetRequiredService<ISiloJoinService>());
        siloJoinMock.Setup(s => s.GetServerWideInviteLinks(It.IsAny<string>())).Returns([revokedInvite]);
        siloJoinMock
            .Setup(s => s.DeleteInviteLink(revokedInvite.Id, _admin.Id))
            .Returns(Spokes_Server.Core.Helpers.SpokesResult.Success());

        var profile = _db.CompanyProfile.Get();
        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        var deleteBtn = cut.Find("button[title='Delete Forever']");
        await cut.InvokeAsync(() => deleteBtn.Click());

        siloJoinMock.Verify(s => s.DeleteInviteLink(revokedInvite.Id, _admin.Id), Times.Once);
    }

    [Fact]
    public void TogglingLocalTurnstileOff_PreservesSavedKeysAcrossSave()
    {
        var socialService = Services.GetRequiredService<SocialAuthService>();
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "1x00000000000000000000AA";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "1x0000000000000000000000000000000AA");
        profile.Auth.SocialAuth.IsLocalTurnstileEnabled = false;
        _db.CompanyProfile.Save(profile);

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        // Key inputs stay hidden while toggled OFF
        Assert.DoesNotContain("Turnstile Site Key", cut.Markup, StringComparison.Ordinal);

        // Saving while toggled OFF must preserve saved Site Key and Encrypted Secret Key
        cut.Instance.ApplyPendingSecretsToProfile();

        Assert.Equal("1x00000000000000000000AA", profile.Auth.SocialAuth.LocalTurnstileSiteKey);
        Assert.True(profile.Auth.SocialAuth.HasLocalTurnstileConfigured);
        Assert.False(profile.Auth.SocialAuth.IsLocalTurnstileEnabled);
        Assert.False(profile.Auth.SocialAuth.IsLocalTurnstileActive);
    }

    [Fact]
    public void DisablingSocialLogin_PreservesSavedAccessCodeAndTurnstileSecretsOnSave()
    {
        var socialService = Services.GetRequiredService<SocialAuthService>();
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = false;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        profile.Auth.SocialAuth.LocalTurnstileSiteKey = "0x4AAAAAAA_TEST_SITE_KEY";
        socialService.SetLocalTurnstileSecret(profile.Auth.SocialAuth, "0x4AAAAAAA_TEST_SECRET");
        _db.CompanyProfile.Save(profile);
        Assert.True(socialService.AddServerAccessCode("Family", "ACME-2026").IsSuccess);
        profile = _db.CompanyProfile.Get();

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        // Saving while Card 4 is hidden must not erase saved gating or Turnstile secrets
        cut.Instance.ApplyPendingSecretsToProfile();

        var savedCode = Assert.Single(socialService.GetServerAccessCodes());
        Assert.Equal("ACME-2026", socialService.TryDecryptServerAccessCode(savedCode));
        Assert.Equal("0x4AAAAAAA_TEST_SITE_KEY", profile.Auth.SocialAuth.LocalTurnstileSiteKey);
        Assert.True(profile.Auth.SocialAuth.HasLocalTurnstileConfigured);
    }

    [Fact]
    public async Task ReusableServerAccessCodes_AddMultipleAndDelete_PersistsImmediatelyToDisk()
    {
        var socialService = Services.GetRequiredService<SocialAuthService>();
        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.GateMode = SocialAuthGateMode.CodeRequired;
        _db.CompanyProfile.Save(profile);

        Assert.True(socialService.AddServerAccessCode("Parents", "PARENTS-2026").IsSuccess);
        var second = socialService.AddServerAccessCode("Cousins", "COUSINS-2026");
        Assert.True(second.IsSuccess);

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, _db.CompanyProfile.Get())
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        Assert.Contains("PARENTS-2026", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("COUSINS-2026", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Parents", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Cousins", cut.Markup, StringComparison.Ordinal);

        // Delete the first listed code (most recent: Cousins) via UI delete button
        var deleteButtons = cut.FindAll("button[aria-label='Delete']");
        Assert.Equal(2, deleteButtons.Count);
        await deleteButtons[0].ClickAsync();

        var remaining = Assert.Single(socialService.GetServerAccessCodes());
        Assert.Equal("PARENTS-2026", socialService.TryDecryptServerAccessCode(remaining));
        Assert.DoesNotContain("COUSINS-2026", cut.Markup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(IdpType.BuiltInCasdoor, IdpType.External, "Built-in Casdoor", "External Provider (OIDC)")]
    [InlineData(IdpType.External, IdpType.BuiltInCasdoor, "External Provider (OIDC)", "Built-in Casdoor")]
    public async Task PrimaryProviderSelect_WhenChangeIsCancelled_RevertsDisplayedSelectionAndAllowsRetry(
        IdpType initialType,
        IdpType attemptedType,
        string expectedOriginalText,
        string attemptedOptionText)
    {
        var popoverProvider = Render<MudPopoverProvider>();
        var profile = _db.CompanyProfile.Get();
        var systemConfig = new SystemConfig { ProviderType = initialType };
        var callbackInvocations = new List<IdpType>();

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, systemConfig)
            .Add(p => p.CurrentUser, _admin)
            .Add(p => p.OnProviderTypeChanged, EventCallback.Factory.Create<IdpType>(this, async v =>
            {
                callbackInvocations.Add(v);
                // Simulate awaiting IdpWarningDialog and cancelling (leave systemConfig.ProviderType untouched)
                await Task.Yield();
            })));

        async Task SelectOptionAsync(string optionText)
        {
            var select = cut.FindComponent<MudSelect<IdpType>>();
            await select.Find("div.mud-input-control").MouseDownAsync();
            var option = popoverProvider.FindAll("div.mud-list-item")
                .Single(el => el.TextContent.Contains(optionText, StringComparison.Ordinal));
            await option.ClickAsync();
        }

        await SelectOptionAsync(attemptedOptionText);

        Assert.Single(callbackInvocations);
        Assert.Equal(attemptedType, callbackInvocations[0]);
        Assert.Equal(initialType, systemConfig.ProviderType);

        var revertedSelect = cut.FindComponent<MudSelect<IdpType>>();
        Assert.Contains(expectedOriginalText, revertedSelect.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(attemptedOptionText, revertedSelect.Markup, StringComparison.Ordinal);
        Assert.Equal(initialType == IdpType.External, cut.Markup.Contains("External Provider Configuration", StringComparison.Ordinal));

        // Selecting the rejected option a second time must fire OnProviderTypeChanged again
        await SelectOptionAsync(attemptedOptionText);

        Assert.Equal(2, callbackInvocations.Count);
        Assert.Equal(attemptedType, callbackInvocations[1]);
        var retriedSelect = cut.FindComponent<MudSelect<IdpType>>();
        Assert.Contains(expectedOriginalText, retriedSelect.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(attemptedOptionText, retriedSelect.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrimaryProviderSelect_WhenChangeIsConfirmed_UpdatesSelectionAndShowsExternalFields()
    {
        var popoverProvider = Render<MudPopoverProvider>();
        var profile = _db.CompanyProfile.Get();
        var systemConfig = new SystemConfig { ProviderType = IdpType.BuiltInCasdoor };

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, systemConfig)
            .Add(p => p.CurrentUser, _admin)
            .Add(p => p.OnProviderTypeChanged, EventCallback.Factory.Create<IdpType>(this, async v =>
            {
                await Task.Yield();
                systemConfig.ProviderType = v;
            })));

        var select = cut.FindComponent<MudSelect<IdpType>>();
        await select.Find("div.mud-input-control").MouseDownAsync();
        var externalOption = popoverProvider.FindAll("div.mud-list-item")
            .Single(el => el.TextContent.Contains("External Provider (OIDC)", StringComparison.Ordinal));
        await externalOption.ClickAsync();

        Assert.Equal(IdpType.External, systemConfig.ProviderType);
        var updatedSelect = cut.FindComponent<MudSelect<IdpType>>();
        Assert.Contains("External Provider (OIDC)", updatedSelect.Markup, StringComparison.Ordinal);
        Assert.Contains("External Provider Configuration", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpiredLicense_DisablesSocialLoginAndAllControls_WhileKeepingPanelExpandableAndPreservingConfig()
    {
        var serverConfig = _db.ServerConfigs.GetOrCreateGlobalConfig();
        using (var escrow = RSA.Create(2048))
        {
            serverConfig.ServerMasterRsaPublicKey = escrow.ToXmlString(false);
        }
        serverConfig.RelayTrialTicket = new RelayTrialTicket
        {
            Fingerprint = RelayTrialTicketService.ComputeFingerprint(serverConfig.ServerMasterRsaPublicKey)!,
            IssuedAt = DateTime.UtcNow.AddMonths(-3).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ExpiresAt = DateTime.UtcNow.AddDays(-5).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Signature = "test-expired-signature"
        };
        _db.ServerConfigs.Save(serverConfig);

        var profile = _db.CompanyProfile.Get();
        profile.Auth.SocialAuth.Enabled = true;
        profile.Auth.SocialAuth.AllowUserSelfLinking = true;
        profile.Auth.SocialAuth.EnabledProviders = [SocialAuthProviders.Google, SocialAuthProviders.Apple];

        var cut = Render<LoginIdentitySettingsSection>(parameters => parameters
            .Add(p => p.Profile, profile)
            .Add(p => p.SystemConfig, new SystemConfig())
            .Add(p => p.CurrentUser, _admin));

        var socialCard = cut.FindComponent<Spokes_Server.Components.Shared.FeatureSettingsCard>();
        Assert.False(socialCard.Instance.IsEnabled);
        Assert.True(socialCard.Instance.SwitchDisabled);
        Assert.True(socialCard.Instance.AllowExpandWhenDisabled);

        // Panel starts collapsed when disabled, but the expand button remains clickable so admins can inspect available features
        var collapse = socialCard.FindComponent<MudCollapse>();
        Assert.False(collapse.Instance.Expanded);

        var expandBtn = socialCard.Find("button[aria-label='Expand']");
        Assert.False(expandBtn.HasAttribute("disabled"));
        await expandBtn.ClickAsync();
        Assert.True(socialCard.FindComponent<MudCollapse>().Instance.Expanded);

        // Expired servers show the license-required warning and never the active trial notice
        var socialCardMarkup = WebUtility.HtmlDecode(socialCard.Markup);
        Assert.Contains("An active Spokes Pass (or 2-month free trial) is required for Relayed Social Login.", socialCardMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain("Included in your 2-month free Spokes Relay trial.", socialCardMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain("else if", socialCardMarkup, StringComparison.Ordinal);

        // Every switch in the Social Identity Providers card (master toggle + 5 providers + self-linking) is OFF and disabled
        var allSocialSwitches = socialCard.FindComponents<MudSwitch<bool>>();
        Assert.Equal(1 + SocialAuthProviders.Catalog.Count + 1, allSocialSwitches.Count);
        Assert.All(allSocialSwitches, sw =>
        {
            Assert.True(sw.Instance.Disabled);
            var checkbox = sw.Find("input[type='checkbox']");
            Assert.True(checkbox.HasAttribute("disabled"));
            Assert.False(checkbox.HasAttribute("checked"));
        });

        // Dependent social UI stays gated off while expired
        var primaryModeSelect = cut.FindComponent<MudSelect<PrimaryLoginButtonMode>>();
        Assert.True(primaryModeSelect.Instance.Disabled);
        Assert.DoesNotContain("Social Access Gating", cut.Markup, StringComparison.Ordinal);

        // Previously saved configuration is preserved intact for when the Spokes Pass is renewed
        Assert.True(profile.Auth.SocialAuth.Enabled);
        Assert.True(profile.Auth.SocialAuth.AllowUserSelfLinking);
        Assert.Contains(SocialAuthProviders.Google, profile.Auth.SocialAuth.EnabledProviders);

        // Panel can be collapsed again cleanly
        await socialCard.Find("button[aria-label='Collapse']").ClickAsync();
        Assert.False(socialCard.FindComponent<MudCollapse>().Instance.Expanded);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch { }
            }
        }

        base.Dispose(disposing);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler());

        private sealed class StubHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"providers\":[]}")
                });
        }
    }
}
