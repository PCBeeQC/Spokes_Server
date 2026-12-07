using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;
using Spokes_Server.Tests.Helpers;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Storage;

public class FileAuthorizationServiceTests : TestDataTestBase
{
    private readonly AlbumRepository _albums;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly ScopedKeystoreService _keystore;
    private readonly Mock<ICryptoService> _mockCrypto;
    private readonly AlbumService _albumService;
    private readonly FileAuthorizationService _service;
    private readonly RSA _rsa;
    private readonly string _privateKeyXml;

    public FileAuthorizationServiceTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "DataPath", _testDataPath }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        }).Build();

        var writer = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _albums = new AlbumRepository(writer, config);
        _channels = new ChatChannelRepository(writer, config);
        _employees = new EmployeeRepository(writer, config);
        _companyProfiles = new CompanyProfileRepository(writer, config);

        var dataProtection = new EphemeralDataProtectionProvider();
        _keystore = new ScopedKeystoreService(dataProtection);
        _mockCrypto = new Mock<ICryptoService>();

        _rsa = RSA.Create(2048);
        _privateKeyXml = _rsa.ToXmlString(true);

        _keystore.Unlock(_privateKeyXml);

        var testDb = TestDatabaseFactory.Create();
        var escrow = new ServerEscrowService(testDb.CompanyProfile, testDb.ServerConfigs, _mockCrypto.Object);
        var fasComm = new CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!);
        var fasHr = new HrContext(_employees, new Spokes_Server.Core.Data.Repositories.HR.TeamRepository(writer, config), null!);
        _albumService = new AlbumService(fasComm, fasHr, _mockCrypto.Object, escrow, new ChatAuthorizationService(fasComm, fasHr));

        _service = CreateService();
    }

    private FileAuthorizationService CreateService(ScopedKeystoreService? keystore = null, IEnumerable<IFileAccessProvider>? providers = null)
    {
        var ks = keystore ?? _keystore;
        var resolvers = new IFileKeyResolver[]
        {
            new ChatFileKeyResolver(_channels, ks, _mockCrypto.Object),
            new AlbumFileKeyResolver(_albums, _albumService, ks)
        };
        return new FileAuthorizationService(providers ?? [], resolvers, _companyProfiles);
    }

    [Fact]
    public void ResolveAlbumKey_WhenTokenKeyProvided_ReturnsTokenKeyImmediately()
    {
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);
        _albums.Save(new Album { Id = "alb1", OwnerId = "user1", IsEncrypted = true, EncryptedAlbumKeys = new Dictionary<string, string> { { "user1", "encrypted_album_key" } } });
        var result = _service.ResolveAlbumKey("alb1", user, "custom_token_key");
        Assert.True(result.IsSuccess);
        Assert.Equal("custom_token_key", result.EncryptionKey);
    }

    [Fact]
    public void ResolveAlbumKey_WhenAlbumNotEncrypted_ReturnsNotEncrypted()
    {
        var album = new Album { Id = "alb_unenc", IsEncrypted = false };
        _albums.Save(album);

        var result = _service.ResolveAlbumKey("alb_unenc", new Employee { Id = "user1" });
        Assert.False(result.IsEncrypted);
        Assert.Null(result.EncryptionKey);
    }

    [Fact]
    public void ResolveAlbumKey_WhenAlbumEncryptedAndUserHasKey_ReturnsDecryptedKey()
    {
        var album = new Album
        {
            Id = "alb_enc", OwnerId = "user1",
            IsEncrypted = true,
            EncryptedAlbumKeys = new Dictionary<string, string> { { "user1", "encrypted_album_key" } }
        };
        _albums.Save(album);

        _mockCrypto.Setup(c => c.DecryptRsa("encrypted_album_key", _privateKeyXml))
            .Returns("plain_aes_key");

        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);
        var result = _service.ResolveAlbumKey("alb_enc", user);
        Assert.True(result.IsSuccess);
        Assert.True(result.IsEncrypted);
        Assert.Equal("plain_aes_key", result.EncryptionKey);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void ResolveAlbumKey_WhenVaultLocked_ReturnsLockedReason()
    {
        var lockedKeystore = new ScopedKeystoreService(new EphemeralDataProtectionProvider());
        var serviceWithLockedKeystore = CreateService(lockedKeystore);

        var album = new Album
        {
            Id = "alb_enc_locked", OwnerId = "user1",
            IsEncrypted = true,
            EncryptedAlbumKeys = new Dictionary<string, string> { { "user1", "encrypted_key" } }
        };
        _albums.Save(album);

        var result = serviceWithLockedKeystore.ResolveDownloadKey("albums", "alb_enc_locked", new Employee { Id = "user1" });
        Assert.False(result.IsSuccess);
        Assert.Equal("Your Secure Vault is locked. Unlock your vault to access this album.", result.ErrorMessage);
    }

    [Fact]
    public void ResolveChannelKey_WhenTokenKeyProvided_ReturnsTokenKey()
    {
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);
        _channels.Save(new ChatChannel { Id = "chan1", IsEncrypted = true, EncryptedChannelKeys = new Dictionary<string, string> { { "user1", "enc_chan_key" } } });
        var result = _service.ResolveChannelKey("chan1", user, "token_key");

        Assert.True(result.IsSuccess);
        Assert.Equal("token_key", result.EncryptionKey);
    }

    [Fact]
    public void ResolveChannelKey_WhenChannelNotEncrypted_ReturnsNotEncrypted()
    {
        var channel = new ChatChannel { Id = "chan_unenc", IsEncrypted = false };
        _channels.Save(channel);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        var result = _service.ResolveChannelKey("chan_unenc", user);
        Assert.False(result.IsEncrypted);
        Assert.Null(result.EncryptionKey);
    }

    [Fact]
    public void ResolveChannelKey_WhenVaultLocked_ReturnsLockedReason()
    {
        var lockedKeystore = new ScopedKeystoreService(new EphemeralDataProtectionProvider());
        var serviceWithLockedKeystore = CreateService(lockedKeystore);

        var channel = new ChatChannel { Id = "chan_enc", IsEncrypted = true };
        _channels.Save(channel);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        var result = serviceWithLockedKeystore.ResolveChannelKey("chan_enc", user);
        Assert.False(result.IsSuccess);
        Assert.True(result.IsEncrypted);
        Assert.Null(result.EncryptionKey);
        Assert.Equal("You do not have the encryption key for this channel.", result.ErrorMessage);
    }

    [Fact]
    public void ResolveChannelKey_WhenUserMissingChannelKey_ReturnsMissingKeyReason()
    {
        var channel = new ChatChannel { Id = "chan_enc_nokey", IsEncrypted = true };
        _channels.Save(channel);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        var result = _service.ResolveChannelKey("chan_enc_nokey", user);
        Assert.False(result.IsSuccess);
        Assert.Equal("You do not have the encryption key for this channel.", result.ErrorMessage);
    }

    [Fact]
    public void ResolveChannelKey_WhenValid_ReturnsDecryptedChannelKey()
    {
        var channel = new ChatChannel
        {
            Id = "chan_valid",
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string> { { "user1", "enc_chan_key" } }
        };
        _channels.Save(channel);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        _mockCrypto.Setup(c => c.DecryptRsa("enc_chan_key", _privateKeyXml))
            .Returns("plain_chan_aes");

        var result = _service.ResolveChannelKey("chan_valid", user);
        Assert.True(result.IsSuccess);
        Assert.Equal("plain_chan_aes", result.EncryptionKey);
    }

    [Fact]
    public void ResolveUploadKey_ForChat_ResolvesSuccessOrFailure()
    {
        var channel = new ChatChannel
        {
            Id = "chan_up",
            IsEncrypted = true,
            EncryptedChannelKeys = new Dictionary<string, string> { { "user1", "enc_key" } }
        };
        _channels.Save(channel);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        _mockCrypto.Setup(c => c.DecryptRsa("enc_key", _privateKeyXml)).Returns("plain_key");

        var success = _service.ResolveUploadKey("chat", "chan_up", user);
        Assert.True(success.IsSuccess);
        Assert.True(success.IsEncrypted);
        Assert.Equal("plain_key", success.EncryptionKey);

        var missingUser = new Employee { Id = "user_missing" };
        var failure = _service.ResolveUploadKey("chat", "chan_up", missingUser);
        Assert.False(failure.IsSuccess);
        Assert.Contains("missing token", failure.ErrorMessage);
    }

    [Fact]
    public void ResolveDownloadKey_ForAlbums_ResolvesSuccessOrFailure()
    {
        var album = new Album
        {
            Id = "alb_down", OwnerId = "user1",
            IsEncrypted = true,
            EncryptedAlbumKeys = new Dictionary<string, string> { { "user1", "enc_alb_key" } }
        };
        _albums.Save(album);
        var user = new Employee { Id = "user1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        _employees.Save(user);

        _mockCrypto.Setup(c => c.DecryptRsa("enc_alb_key", _privateKeyXml)).Returns("plain_alb_key");

        var success = _service.ResolveDownloadKey("albums", "alb_down", user);
        Assert.True(success.IsSuccess);
        Assert.True(success.IsEncrypted);
        Assert.Equal("plain_alb_key", success.EncryptionKey);

        var stranger = new Employee { Id = "stranger" };
        var failure = _service.ResolveDownloadKey("albums", "alb_down", stranger);
        Assert.False(failure.IsSuccess);
        Assert.Contains("do not have the encryption key", failure.ErrorMessage);
    }

    [Fact]
    public void CanAccess_And_CanUpload_UseStandardizedParameterOrder_And_DelegateToProvider()
    {
        var mockProvider = new Mock<IFileAccessProvider>();
        mockProvider.Setup(p => p.Category).Returns("custom_cat");
        mockProvider.Setup(p => p.CanAccess(It.IsAny<Employee>(), "ctx_1")).Returns(true);
        mockProvider.Setup(p => p.CanUpload(It.IsAny<Employee>(), "ctx_1")).Returns(false);

        var serviceWithProvider = CreateService(providers: new[] { mockProvider.Object });

        var user = new Employee { Id = "emp_auth" };

        // Test standardized order (category, contextId, user)
        Assert.True(serviceWithProvider.CanAccess("custom_cat", "ctx_1", user));
        Assert.False(serviceWithProvider.CanUpload("custom_cat", "ctx_1", user));

        // Test fail-closed fallback for category with no provider (defaults to false)
        Assert.False(serviceWithProvider.CanAccess("unregistered_cat", "ctx_2", user));
        Assert.False(serviceWithProvider.CanUpload("unregistered_cat", "ctx_2", user));
    }

    [Fact]
    public void PluggableKeyResolvers_ResolveKeysPolymorphicallyWithoutConcreteRepositories()
    {
        var mockResolver = new Mock<IFileKeyResolver>();
        mockResolver.Setup(r => r.Category).Returns("custom_secure");
        mockResolver.Setup(r => r.ResolveUploadKey("ctx_up", It.IsAny<Employee>(), null, false, null))
            .Returns(FileKeyResolutionResult.Success("custom_upload_key"));
        mockResolver.Setup(r => r.ResolveDownloadKey("ctx_down", It.IsAny<Employee>(), null, null))
            .Returns(FileKeyResolutionResult.Success("custom_download_key"));

        var testDb = TestDatabaseFactory.Create();
        var service = new FileAuthorizationService(
            providers: Enumerable.Empty<IFileAccessProvider>(),
            keyResolvers: new[] { mockResolver.Object },
            companyProfiles: testDb.CompanyProfile);

        var user = new Employee { Id = "test_user" };

        var uploadResult = service.ResolveUploadKey("custom_secure", "ctx_up", user);
        Assert.True(uploadResult.IsSuccess);
        Assert.Equal("custom_upload_key", uploadResult.EncryptionKey);

        var downloadResult = service.ResolveDownloadKey("custom_secure", "ctx_down", user);
        Assert.True(downloadResult.IsSuccess);
        Assert.Equal("custom_download_key", downloadResult.EncryptionKey);

        // Unregistered category returns NotEncrypted
        var unencResult = service.ResolveDownloadKey("unknown_cat", "ctx", user);
        Assert.False(unencResult.IsEncrypted);

        // Test encapsulated FileUploadKeyRequest overload
        var request = new FileUploadKeyRequest("custom_secure", "ctx_up", user);
        var requestResult = service.ResolveUploadKey(request);
        Assert.True(requestResult.IsSuccess);
        Assert.Equal("custom_upload_key", requestResult.EncryptionKey);
    }

    [Fact]
    public void FamilyEdition_DeniesBusinessOnlyProvidersEvenForAdmin_AndAllowsSharedFamilyCategories()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "DataPath", _testDataPath },
            { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        }).Build();
        using var writer = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        var companyProfiles = new CompanyProfileRepository(writer, config);
        var profile = companyProfiles.Get();
        profile.Edition = "Family";
        companyProfiles.Save(profile);

        var teams = new TeamRepository(writer, config);
        var chatAuth = new ChatAuthorizationService(
            new CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!),
            new HrContext(_employees, teams, null!));

        var mockBusinessProvider = new Mock<IFileAccessProvider>();
        mockBusinessProvider.SetupGet(p => p.Category).Returns("business_only_cat");
        mockBusinessProvider.SetupGet(p => p.IsBusinessOnly).Returns(true);
        mockBusinessProvider.Setup(p => p.CanAccess(It.IsAny<Employee>(), It.IsAny<string>())).Returns(true);
        mockBusinessProvider.Setup(p => p.CanUpload(It.IsAny<Employee>(), It.IsAny<string>())).Returns(true);

        IFileAccessProvider[] providers =
        [
            mockBusinessProvider.Object,
            new Spokes_Server.Core.Services.Communication.ChatFileAccessProvider(chatAuth, _channels),
            new Spokes_Server.Core.Services.Communication.AlbumFileAccessProvider(_albums, chatAuth, _channels),
            new AvatarFileAccessProvider(_employees),
            new TempFileAccessProvider()
        ];

        var auth = new FileAuthorizationService(providers, [], companyProfiles);
        var admin = new Employee { Id = "emp-admin", IsAdmin = true, IsActive = true };

        Assert.False(auth.CanAccess("business_only_cat", "ctx-1", admin));
        Assert.False(auth.CanUpload("business_only_cat", "ctx-1", admin));

        string[] sharedCategories = ["chat", "albums", "avatars", "temp"];
        foreach (var category in sharedCategories)
        {
            Assert.False(providers.Single(p => p.Category == category).IsBusinessOnly, $"Shared category '{category}' must not be marked BusinessOnly.");
        }
    }
}
