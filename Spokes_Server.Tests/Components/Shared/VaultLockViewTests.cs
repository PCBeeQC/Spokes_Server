using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Tests.TestHelpers;
using Xunit;

namespace Spokes_Server.Tests.Components.Shared;

public class VaultLockViewTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly ICryptoService _crypto;
    private readonly ServerEscrowService _escrow;
    private readonly ChatSecurityService _chatSecurity;
    private readonly ScopedKeystoreService _scopedKeystore;

    public VaultLockViewTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_VaultLockViewTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddMemoryCache();
        Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Services.AddHttpContextAccessor();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataPath"] = _testDataDir,
            ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
        }).Build();

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSpokesConfiguration(config);
        Services.AddSpokesDatabase();
        Services.AddSpokesCoreServices();

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "emp-alex"),
                new Claim("EmployeeId", "emp-alex"),
                new Claim("SessionId", "sess-alex-1")
            ],
            authenticationType: "TestAuth");
        var mockAuthProvider = new Mock<AuthenticationStateProvider>();
        mockAuthProvider.Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));

        Services.AddSingleton<AuthenticationStateProvider>(mockAuthProvider.Object);
        Services.AddTestSessionService(asSingleton: true);
        Services.AddTestUserService();

        _db = Services.GetRequiredService<Database>();
        _crypto = Services.GetRequiredService<ICryptoService>();
        _escrow = Services.GetRequiredService<ServerEscrowService>();
        _escrow.Initialize();
        _chatSecurity = Services.GetRequiredService<ChatSecurityService>();
        _scopedKeystore = Services.GetRequiredService<ScopedKeystoreService>();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, recursive: true); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    [Fact]
    public void NewUserWithoutVault_OnEncryptedPublicChannel_RendersSetUpVaultPasswordButton()
    {
        var user = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(user);

        var channel = new ChatChannel
        {
            Id = "chan-announcements",
            Name = "Announcements",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string>
            {
                ["ServerMaster"] = _crypto.EncryptRsa(_crypto.GenerateAesKeyBase64(), _escrow.EscrowPublicKey!)
            }
        };
        _db.ChatChannels.Save(channel);

        var status = _chatSecurity.EvaluateChannelVaultStatus(channel, user, _scopedKeystore.IsUnlocked);
        Assert.Equal(ChatChannelVaultStatus.NeedsVaultSetup, status);

        var cut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Secure Channel")
            .Add(x => x.ButtonText, "Unlock Channel")
            .Add(x => x.IsNotOnAccessList, status is ChatChannelVaultStatus.WaitingForKeySync or ChatChannelVaultStatus.NotOnAccessList)
            .Add(x => x.CurrentUser, user));

        Assert.Contains("Set Up Vault Password", cut.Markup);
        Assert.DoesNotContain("not on the access list", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EscrowedPublicChannel_UserUnlocksVault_ClaimsEscrowKeyAndReachesReady()
    {
        const string vaultPassword = "SyntheticVaultPassword123!";
        var (pubAlex, privAlex) = _crypto.GenerateRsaKeyPair();
        var kek = _crypto.DeriveKeyFromPassword(vaultPassword, "emp-alex");
        var encPrivAlex = _crypto.EncryptAes(privAlex, kek);

        var user = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            PublicKey = pubAlex,
            EncryptedPrivateKey = encPrivAlex,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(user);

        var channelAesKey = _crypto.GenerateAesKeyBase64();
        var channel = new ChatChannel
        {
            Id = "chan-escrow-unlock",
            Name = "Announcements",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string>
            {
                ["ServerMaster"] = _crypto.EncryptRsa(channelAesKey, _escrow.EscrowPublicKey!)
            }
        };
        _db.ChatChannels.Save(channel);

        var initialStatus = _chatSecurity.EvaluateChannelVaultStatus(channel, user, _scopedKeystore.IsUnlocked);
        Assert.Equal(ChatChannelVaultStatus.LockedNeedsUnlock, initialStatus);

        bool unlockedCallbackInvoked = false;
        var cut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Secure Channel")
            .Add(x => x.ButtonText, "Unlock Channel")
            .Add(x => x.IsNotOnAccessList, false)
            .Add(x => x.CurrentUser, user)
            .Add(x => x.OnUnlocked, EventCallback.Factory.Create(this, async () =>
            {
                unlockedCallbackInvoked = true;
                await _chatSecurity.EnsureUserChannelKeyFromEscrowAsync(channel.Id, user.Id);
            })));

        Assert.Contains("Unlock Channel", cut.Markup);

        var passwordInput = cut.Find("input[type='password']");
        passwordInput.Input(vaultPassword);

        var unlockButton = cut.FindAll("button").First(b => b.TextContent.Contains("Unlock Channel", StringComparison.Ordinal));
        await cut.InvokeAsync(() => unlockButton.Click());

        Assert.True(unlockedCallbackInvoked);
        Assert.True(_scopedKeystore.IsUnlocked);

        var updatedChannel = _db.ChatChannels.GetById(channel.Id)!;
        Assert.Equal(ChatChannelVaultStatus.Ready, _chatSecurity.EvaluateChannelVaultStatus(updatedChannel, user, _scopedKeystore.IsUnlocked));
        Assert.True(updatedChannel.TryGetEncryptedKeyForEpoch(0, user.Id, out var userWrapped));
        Assert.Equal(channelAesKey, _crypto.DecryptRsa(userWrapped!, privAlex));
    }

    [Fact]
    public void NonEscrowedChannel_WhenWaitingForKeySync_RendersWaitingStateWithoutPasswordPrompt()
    {
        var user = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            PublicKey = "pub-alex",
            EncryptedPrivateKey = "enc-priv-alex",
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(user);

        var channel = new ChatChannel
        {
            Id = "chan-no-escrow",
            Name = "Legacy Encrypted",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string> { ["emp-owner"] = "owner-key" }
        };
        _db.ChatChannels.Save(channel);

        var status = _chatSecurity.EvaluateChannelVaultStatus(channel, user, isVaultUnlocked: true);
        Assert.Equal(ChatChannelVaultStatus.WaitingForKeySync, status);

        var cut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Waiting for Encryption Key")
            .Add(x => x.Icon, Icons.Material.Filled.HourglassTop)
            .Add(x => x.IsNotOnAccessList, true)
            .Add(x => x.NotOnAccessListText, "Your Chat Vault is ready and you have access to this channel. Waiting for another channel member to open this channel and sync the encryption key with your vault.")
            .Add(x => x.CurrentUser, user));

        Assert.Contains("Waiting for Encryption Key", cut.Markup);
        Assert.Contains("Waiting for another channel member", cut.Markup);
        Assert.Empty(cut.FindAll("input[type='password']"));
    }

    [Fact]
    public void StaleServerMasterChannel_WhenVaultUnlocked_RendersWaitingStateNeverInfiniteSpinner()
    {
        var (pubAlex, privAlex) = _crypto.GenerateRsaKeyPair();
        var (staleEscrowPub, _) = _crypto.GenerateRsaKeyPair();
        var user = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            PublicKey = pubAlex,
            EncryptedPrivateKey = "enc-priv-alex",
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(user);

        var channel = new ChatChannel
        {
            Id = "chan-stale-ui",
            Name = "Legacy Announcements",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string>
            {
                ["ServerMaster"] = _crypto.EncryptRsa(_crypto.GenerateAesKeyBase64(), staleEscrowPub)
            }
        };
        _db.ChatChannels.Save(channel);

        _scopedKeystore.Unlock(privAlex, user.Id);

        var status = _chatSecurity.EvaluateChannelVaultStatus(channel, user, _scopedKeystore.IsUnlocked, isClaimingEscrow: false);
        Assert.Equal(ChatChannelVaultStatus.WaitingForKeySync, status);

        var cut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Waiting for Encryption Key")
            .Add(x => x.Icon, Icons.Material.Filled.HourglassTop)
            .Add(x => x.IsNotOnAccessList, status is ChatChannelVaultStatus.WaitingForKeySync or ChatChannelVaultStatus.NotOnAccessList)
            .Add(x => x.IsCheckingKeystoreCookie, status == ChatChannelVaultStatus.ClaimingEscrowKey)
            .Add(x => x.NotOnAccessListText, "Your Chat Vault is ready and you have access to this channel. Waiting for another channel member to open this channel and sync the encryption key with your vault.")
            .Add(x => x.CheckingText, "Unlocking Secure Channel...")
            .Add(x => x.CurrentUser, user));

        Assert.Contains("Waiting for Encryption Key", cut.Markup);
        Assert.DoesNotContain("Unlocking Secure Channel...", cut.Markup);
    }

    [Fact]
    public void UnlockedVault_WithActiveEscrowClaim_RendersSpinnerOnlyWhileClaiming()
    {
        var (pubAlex, privAlex) = _crypto.GenerateRsaKeyPair();
        var user = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            PublicKey = pubAlex,
            EncryptedPrivateKey = "enc-priv-alex",
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(user);
        _scopedKeystore.Unlock(privAlex, user.Id);

        // When IsCheckingKeystoreCookie is true while unlocked (active ClaimingEscrowKey), spinner shows without cookie subtitle
        var claimingCut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Secure Channel")
            .Add(x => x.IsNotOnAccessList, false)
            .Add(x => x.IsCheckingKeystoreCookie, true)
            .Add(x => x.CheckingText, "Unlocking Secure Channel...")
            .Add(x => x.CurrentUser, user));

        Assert.Contains("Unlocking Secure Channel...", claimingCut.Markup);
        Assert.DoesNotContain("Checking for locally stored credentials", claimingCut.Markup);

        // Defensive check: when unlocked and NOT checking/claiming, never falls into an infinite spinner
        var fallbackCut = Render<VaultLockView>(p => p
            .Add(x => x.Title, "Secure Channel")
            .Add(x => x.IsNotOnAccessList, false)
            .Add(x => x.IsCheckingKeystoreCookie, false)
            .Add(x => x.NotOnAccessListText, "Waiting for key sync.")
            .Add(x => x.CheckingText, "Unlocking Secure Channel...")
            .Add(x => x.CurrentUser, user));

        Assert.DoesNotContain("Unlocking Secure Channel...", fallbackCut.Markup);
        Assert.Contains("Waiting for key sync.", fallbackCut.Markup);
    }
}
