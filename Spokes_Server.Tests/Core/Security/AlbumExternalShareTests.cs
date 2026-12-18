using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SkiaSharp;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;
using Xunit;

namespace Spokes_Server.Tests.Core.Security;

public sealed class AlbumExternalShareTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;
    private readonly IConfiguration _config;
    private readonly ExternalShareLinkRepository _links;
    private readonly ExternalGuestSessionRepository _sessions;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly ServerConfigRepository _serverConfigs;
    private readonly EmployeeRepository _employees;
    private readonly AlbumRepository _albums;
    private readonly ChatChannelRepository _channels;
    private readonly CryptoService _crypto;
    private readonly EncryptionService _encryption;
    private readonly ServerEscrowService _escrow;
    private readonly FileService _fileService;
    private readonly ImageProcessingService _imageService;
    private readonly AlbumExternalShareProvider _provider;
    private readonly ExternalShareService _shareService;
    private readonly AlbumService _albumService;
    private readonly CoreContext _coreContext;
    private readonly HrContext _hrContext;
    private readonly CommunicationContext _commContext;
    private readonly Employee _owner;
    private readonly Employee _otherMember;

    public AlbumExternalShareTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spokes_albumshare_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "synthetic-master-pass-12345"
            })
            .Build();

        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _links = new ExternalShareLinkRepository(_disk, _config);
        _sessions = new ExternalGuestSessionRepository(_disk, _config);
        _companyProfile = new CompanyProfileRepository(_disk, _config);
        _serverConfigs = new ServerConfigRepository(_disk, _config);
        _employees = new EmployeeRepository(_disk, _config);
        _albums = new AlbumRepository(_disk, _config);
        _channels = new ChatChannelRepository(_disk, _config);

        var profile = _companyProfile.GetOrCreate();
        profile.Albums.Enabled = true;
        profile.Albums.DesktopPhotoMaxDimension = 3840;
        profile.Albums.DesktopPhotoQuality = 90;
        profile.ExternalShare.Enabled = true;
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeAlbum] = true;
        profile.ExternalShare.MaxLinkLifetime = new LinkLifetimeDuration { Value = 1, Unit = LinkLifetimeUnit.Never };
        _companyProfile.Save(profile);

        _crypto = new CryptoService();
        _encryption = new EncryptionService(_config);
        _escrow = new ServerEscrowService(_companyProfile, _serverConfigs, _crypto, NullLogger<ServerEscrowService>.Instance, _config);
        _escrow.Initialize();

        _owner = new Employee
        {
            Id = "emp-owner",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use]
        };
        _employees.Save(_owner);

        _otherMember = new Employee
        {
            Id = "emp-other",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test",
            IsActive = true,
            Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use]
        };
        _employees.Save(_otherMember);

        var teams = new TeamRepository(_disk, _config);
        var openIdAccounts = new OpenIdAccountRepository(_disk, _config);
        _coreContext = new CoreContext(
            _companyProfile, openIdAccounts, _serverConfigs, null!, null!, null!,
            externalShareLinks: _links, externalGuestSessions: _sessions);
        _hrContext = new HrContext(_employees, teams, null!);
        _commContext = new CommunicationContext(_channels, null!, null!, null!, null!, _albums, _companyProfile);
        var db = new Database(_hrContext, _commContext, _coreContext);

        var chatAuth = new Mock<IChatAuthorizationService>();
        chatAuth.Setup(c => c.CanUserAccessChannel(It.IsAny<ChatChannel>(), It.IsAny<Employee>())).Returns(true);

        _fileService = new FileService(_config, NullLogger<FileService>.Instance, _crypto);
        _imageService = new ImageProcessingService();

        _provider = new AlbumExternalShareProvider(db, _encryption, _escrow, _crypto);
        _shareService = new ExternalShareService(_coreContext, _hrContext, [_provider], _encryption, NullLogger<ExternalShareService>.Instance);
        _albumService = new AlbumService(
            _commContext,
            _hrContext,
            _crypto,
            _escrow,
            chatAuth.Object,
            NullLogger<AlbumService>.Instance,
            fileTokenService: null,
            fileService: _fileService,
            externalShareService: _shareService);
    }

    public void Dispose()
    {
        try { _disk.Dispose(); } catch { }
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private Album CreateTestAlbum(string title = "Cabin Weekend")
    {
        var result = _albumService.CreateAlbum(new Album { Title = title }, _owner.Id);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result.Value!;
    }

    private ExternalShareCreateResult CreateAlbumLink(
        Album album,
        bool isPublished = false,
        bool allowUploadsAfterPublish = false,
        bool neverExpires = true,
        DateTime? expiresAtUtc = null,
        string? passcode = null,
        bool useShortCode = false,
        int? maxGuestUploads = null,
        string? plainAlbumKeyOverride = null)
    {
        var plainKey = plainAlbumKeyOverride ?? _albumService.GetPlainAlbumKey(album, _owner.Id, currentPrivateKey: null);
        var settingsObj = new AlbumShareSettings
        {
            IsPublished = isPublished,
            AllowUploadsAfterPublish = allowUploadsAfterPublish,
            WelcomeMessage = "Drop your favorite moments here!",
            MaxGuestUploads = maxGuestUploads,
            EncryptedAlbumKey = _provider.WrapAlbumKeyForShare(plainKey)
        };
        var temp = new ExternalShareLink();
        temp.SetSettings(settingsObj);

        var created = _shareService.CreateGrant(_owner, new ExternalShareCreateRequest(
            ResourceType: ExternalShareCapabilities.ResourceTypeAlbum,
            ResourceId: album.Id,
            Capabilities: [ExternalShareCapabilities.Album.Upload, ExternalShareCapabilities.Album.View],
            Label: album.Title,
            ExpiresAtUtc: expiresAtUtc,
            Passcode: passcode,
            UseShortCode: useShortCode,
            Settings: temp.Settings,
            NeverExpires: neverExpires));
        Assert.True(created.IsSuccess, created.ErrorMessage);
        return created.Value!;
    }

    private PublicAlbumController CreatePublicController(ClaimsPrincipal guestPrincipal)
    {
        var services = new ServiceCollection();
        var fileAuthMock = new Mock<IFileAuthorizationService>();
        var authStateProviderMock = new Mock<AuthenticationStateProvider>();
        var userService = new UserService(authStateProviderMock.Object, _hrContext, _coreContext);
        var fileController = new FileController(
            _fileService,
            fileAuthMock.Object,
            _companyProfile,
            NullLogger<FileController>.Instance,
            userService,
            _imageService,
            _channels,
            albums: _albums);
        services.AddTransient(_ => fileController);
        var sp = services.BuildServiceProvider();

        var mediaService = new EventAlbumMediaService(
            _provider,
            _commContext,
            _coreContext,
            _fileService,
            _imageService,
            sp);

        var controller = new PublicAlbumController(
            _shareService,
            _commContext,
            _albumService,
            mediaService);

        var httpContext = new DefaultHttpContext { User = guestPrincipal };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private MemberEventAlbumController CreateMemberController(Employee member)
    {
        var services = new ServiceCollection();
        var userService = new UserService(new Mock<AuthenticationStateProvider>().Object, _hrContext, _coreContext);
        var fileController = new FileController(
            _fileService,
            new Mock<IFileAuthorizationService>().Object,
            _companyProfile,
            NullLogger<FileController>.Instance,
            userService,
            _imageService,
            _channels,
            albums: _albums);
        services.AddTransient(_ => fileController);
        var sp = services.BuildServiceProvider();

        var mediaService = new EventAlbumMediaService(
            _provider,
            _commContext,
            _coreContext,
            _fileService,
            _imageService,
            sp);

        var controller = new MemberEventAlbumController(
            _shareService,
            userService,
            _commContext,
            _albumService,
            mediaService);

        var memberPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("EmployeeId", member.Id),
            new Claim(ClaimTypes.Name, member.FullName)
        ], "TestMemberAuth"));

        var httpContext = new DefaultHttpContext { User = memberPrincipal };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static IFormFile CreateSyntheticJpegFormFile(string fileName, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SteelBlue);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        var bytes = data.ToArray();
        var ms = new MemoryStream(bytes);
        return new FormFile(ms, 0, bytes.Length, "files", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
    }

    [Fact]
    public void AlbumExternalShareProvider_EnforcesOwnerOnly_ShortCodePasscode_AndVaultKey()
    {
        var album = CreateTestAlbum("Birthday Dinner");
        var temp = new ExternalShareLink();
        temp.SetSettings(new AlbumShareSettings());

        // Non-owner cannot create external link
        var nonOwnerResult = _shareService.CreateGrant(_otherMember, new ExternalShareCreateRequest(
            ExternalShareCapabilities.ResourceTypeAlbum,
            album.Id,
            [ExternalShareCapabilities.Album.Upload, ExternalShareCapabilities.Album.View],
            album.Title,
            Settings: temp.Settings));
        Assert.False(nonOwnerResult.IsSuccess);
        Assert.Equal("FORBIDDEN", nonOwnerResult.Code);

        // Short code without passcode is rejected
        var shortNoPass = _shareService.CreateGrant(_owner, new ExternalShareCreateRequest(
            ExternalShareCapabilities.ResourceTypeAlbum,
            album.Id,
            [ExternalShareCapabilities.Album.Upload, ExternalShareCapabilities.Album.View],
            album.Title,
            UseShortCode: true,
            Passcode: null,
            Settings: temp.Settings));
        Assert.False(shortNoPass.IsSuccess);
        Assert.Equal("SHORT_CODE_REQUIRES_PASSCODE", shortNoPass.Code);

        // Vault-only album (no Escrow) requires wrapped key when creating share link
        album.EncryptedAlbumKeys.Remove("Escrow");
        _albums.Save(album);
        var missingKeyResult = _shareService.CreateGrant(_owner, new ExternalShareCreateRequest(
            ExternalShareCapabilities.ResourceTypeAlbum,
            album.Id,
            [ExternalShareCapabilities.Album.Upload, ExternalShareCapabilities.Album.View],
            album.Title,
            Settings: temp.Settings));
        Assert.False(missingKeyResult.IsSuccess);
        Assert.Equal("ALBUM_KEY_REQUIRED", missingKeyResult.Code);
    }

    [Fact]
    public async Task GuestSessionResume_PreservesSessionId_AndLongerAlbumDuration()
    {
        var album = CreateTestAlbum("Wedding Reception");
        var created = CreateAlbumLink(album, neverExpires: true);

        var redeemed = await _shareService.RedeemAsync(created.RawToken, passcode: null, remoteIp: "198.51.100.10", initialDisplayName: "Uncle Sam");
        Assert.True(redeemed.IsSuccess, redeemed.ErrorMessage);
        Assert.Equal("Uncle Sam", redeemed.Value!.Session.DisplayName);
        Assert.True(redeemed.Value.Session.ExpiresAtUtc > DateTime.UtcNow.AddDays(25));

        // Reopening the exact same link with the same cookie resumes the existing session instead of creating a new one
        var resumed = _shareService.TryResumeGuestSessionForLink(redeemed.Value.RawSessionToken, created.Link);
        Assert.NotNull(resumed);
        Assert.Equal(redeemed.Value.Session.Id, resumed!.Id);

        // A cookie from Link 1 cannot resume on Link 2
        var album2 = CreateTestAlbum("Other Party");
        var created2 = CreateAlbumLink(album2, neverExpires: true);
        Assert.Null(_shareService.TryResumeGuestSessionForLink(redeemed.Value.RawSessionToken, created2.Link));
    }

    [Fact]
    public async Task CollectingVsPublished_EnforcesStrictOwnOnlyVisibility_DeleteMistakes_AndPublishReveal()
    {
        var album = CreateTestAlbum("Summer Reunion");
        var created = CreateAlbumLink(album, isPublished: false, allowUploadsAfterPublish: false);

        var guestA = (await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.21", "Alex Guest")).Value!;
        var guestB = (await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.22", "Taylor Guest")).Value!;

        var principalA = new ClaimsPrincipal(_shareService.BuildGuestIdentity(guestA.Link, guestA.Session));
        var principalB = new ClaimsPrincipal(_shareService.BuildGuestIdentity(guestB.Link, guestB.Session));

        var controllerA = CreatePublicController(principalA);
        var controllerB = CreatePublicController(principalB);

        // Guest A uploads two photos while Collecting
        var files = new FormFileCollection
        {
            CreateSyntheticJpegFormFile("sunset.jpg", 800, 600),
            CreateSyntheticJpegFormFile("blurry.jpg", 640, 480)
        };
        var uploadAction = await controllerA.UploadMediaAsync(created.Link.Id, files);
        var okUpload = Assert.IsType<OkObjectResult>(uploadAction);
        var uploaded = Assert.IsType<List<PublicAlbumUploadResultDto>>(okUpload.Value);
        Assert.Equal(2, uploaded.Count);

        var keepId = uploaded[0].MediaId;
        var mistakeId = uploaded[1].MediaId;

        // Guest A can view their own uploaded photo and thumbnail while Collecting
        var ownMediaRes = await controllerA.GetMediaAsync(created.Link.Id, keepId);
        Assert.IsAssignableFrom<FileResult>(ownMediaRes);
        var ownThumbRes = await controllerA.GetMediaThumbnailAsync(created.Link.Id, keepId, "sm");
        Assert.IsAssignableFrom<FileResult>(ownThumbRes);

        // Guest B CANNOT view Guest A's photo or thumbnail while Collecting (fail-closed 404)
        var otherMediaRes = await controllerB.GetMediaAsync(created.Link.Id, keepId);
        Assert.IsType<NotFoundResult>(otherMediaRes);
        var otherThumbRes = await controllerB.GetMediaThumbnailAsync(created.Link.Id, keepId, "sm");
        Assert.IsType<NotFoundResult>(otherThumbRes);

        // Guest B CANNOT delete Guest A's photo (fail-closed 404)
        var crossDeleteRes = await controllerB.DeleteOwnMediaAsync(created.Link.Id, mistakeId);
        Assert.IsType<NotFoundResult>(crossDeleteRes);

        // Guest A CAN delete their own mistake
        var ownDeleteRes = await controllerA.DeleteOwnMediaAsync(created.Link.Id, mistakeId);
        Assert.IsType<OkObjectResult>(ownDeleteRes);
        Assert.Single(_albums.GetById(album.Id)!.Media);

        // Owner publishes the album on the exact same link (default: AllowUploadsAfterPublish = false)
        string? updatedGrantId = null;
        _shareService.OnGrantUpdated += id => updatedGrantId = id;
        var publishResult = _shareService.UpdateGrantSettings(created.Link.Id, _owner, link =>
        {
            var s = link.GetSettings<AlbumShareSettings>();
            s.IsPublished = true;
            s.PublishedAtUtc = DateTime.UtcNow;
            link.SetSettings(s);
        });
        Assert.True(publishResult.IsSuccess);
        Assert.Equal(created.Link.Id, updatedGrantId);

        // Now Guest B CAN view and download Guest A's curated photo on the same link!
        var publishedMediaRes = await controllerB.GetMediaAsync(created.Link.Id, keepId, download: true);
        var fileRes = Assert.IsAssignableFrom<FileResult>(publishedMediaRes);
        Assert.Equal("sunset.jpg", fileRes.FileDownloadName);

        // Uploads are locked by default after Publish
        var lateUploadFiles = new FormFileCollection { CreateSyntheticJpegFormFile("late.jpg", 400, 300) };
        var lockedUploadRes = await controllerA.UploadMediaAsync(created.Link.Id, lateUploadFiles);
        var lockedObj = Assert.IsType<ObjectResult>(lockedUploadRes);
        Assert.Equal(StatusCodes.Status403Forbidden, lockedObj.StatusCode);

        // Owner toggles AllowUploadsAfterPublish = true -> late uploads succeed
        var allowLateRes = _shareService.UpdateGrantSettings(created.Link.Id, _owner, link =>
        {
            var s = link.GetSettings<AlbumShareSettings>();
            s.AllowUploadsAfterPublish = true;
            link.SetSettings(s);
        });
        Assert.True(allowLateRes.IsSuccess);
        var lateAllowedRes = await controllerA.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("late2.jpg", 400, 300) });
        Assert.IsType<OkObjectResult>(lateAllowedRes);
        Assert.Equal(2, _albums.GetById(album.Id)!.Media.Count);
    }

    [Fact]
    public async Task PerAlbumQualityOverrides_PersistAcrossReload_AndApplyToGuestUploads()
    {
        var album = CreateTestAlbum("High-Res Shoot");

        // Non-owner cannot change quality overrides
        var forbidden = _albumService.UpdateAlbumQualityOverrides(album.Id, _otherMember.Id, new AlbumQualityOverrides
        {
            DesktopPhotoMaxDimension = 500
        });
        Assert.False(forbidden.IsSuccess);
        Assert.Equal("FORBIDDEN", forbidden.Code);

        // Owner sets explicit 400px desktop max override
        var saved = _albumService.UpdateAlbumQualityOverrides(album.Id, _owner.Id, new AlbumQualityOverrides
        {
            DesktopPhotoMaxDimension = 400,
            DesktopPhotoQuality = 80,
            MobilePhotoMaxDimension = 0 // explicit Original must be preserved (not treated as unset!)
        });
        Assert.True(saved.IsSuccess);

        // Verify persistence across repository reload
        await _disk.FlushAllAsync();
        var reloadedRepo = new AlbumRepository(_disk, _config);
        var reloadedAlbum = reloadedRepo.GetById(album.Id);
        Assert.NotNull(reloadedAlbum?.QualityOverrides);
        Assert.Equal(400, reloadedAlbum!.QualityOverrides!.DesktopPhotoMaxDimension);
        Assert.Equal(80, reloadedAlbum.QualityOverrides.DesktopPhotoQuality);
        Assert.Equal(0, reloadedAlbum.QualityOverrides.MobilePhotoMaxDimension);

        var effective = reloadedAlbum.QualityOverrides.ResolveEffective(_companyProfile.Get().Albums);
        Assert.Equal(400, effective.DesktopPhotoMaxDimension);
        Assert.Equal(0, effective.MobilePhotoMaxDimension);
        Assert.Equal(90, effective.MobilePhotoQuality); // inherited from server default

        // Guest upload to this album respects the 400px server-side resize override
        var created = CreateAlbumLink(album);
        var guest = (await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.30")).Value!;
        var controller = CreatePublicController(new ClaimsPrincipal(_shareService.BuildGuestIdentity(guest.Link, guest.Session)));

        var uploadRes = await controller.UploadMediaAsync(created.Link.Id, new FormFileCollection
        {
            CreateSyntheticJpegFormFile("large.jpg", 1200, 800)
        });
        var ok = Assert.IsType<OkObjectResult>(uploadRes);
        var items = Assert.IsType<List<PublicAlbumUploadResultDto>>(ok.Value);
        Assert.Single(items);
        Assert.Equal(400, items[0].ImageWidth);
        Assert.True(items[0].ImageHeight is > 0 and <= 400);

        // Switching album override to 0 (Original) preserves full 1200x800 dimensions
        Assert.True(_albumService.UpdateAlbumQualityOverrides(album.Id, _owner.Id, new AlbumQualityOverrides
        {
            DesktopPhotoMaxDimension = 0
        }).IsSuccess);

        var origRes = await controller.UploadMediaAsync(created.Link.Id, new FormFileCollection
        {
            CreateSyntheticJpegFormFile("original.jpg", 1200, 800)
        });
        var origOk = Assert.IsType<OkObjectResult>(origRes);
        var origItems = Assert.IsType<List<PublicAlbumUploadResultDto>>(origOk.Value);
        Assert.Equal(1200, origItems[0].ImageWidth);
        Assert.Equal(800, origItems[0].ImageHeight);
    }

    [Fact]
    public async Task DeleteAlbum_AndAdminKillSwitches_CascadeRevokeExternalAlbumLinks()
    {
        var album = CreateTestAlbum("Temporary Event");
        var created = CreateAlbumLink(album, neverExpires: true);
        Assert.Null(created.Link.ExpiresAtUtc);
        Assert.NotNull(_shareService.ResolveActiveLinkByRawToken(created.RawToken));

        // Disabling album external sharing in Admin Settings immediately blocks the link
        var profile = _companyProfile.Get();
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeAlbum] = false;
        _companyProfile.Save(profile);
        Assert.Null(_shareService.ResolveActiveLinkByRawToken(created.RawToken));

        // Re-enabling restores it
        profile.ExternalShare.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeAlbum] = true;
        _companyProfile.Save(profile);
        Assert.NotNull(_shareService.ResolveActiveLinkByRawToken(created.RawToken));

        // Deleting the album cascades revocation to the share link permanently
        var del = await _albumService.DeleteAlbumAsync(album.Id, _owner.Id);
        Assert.True(del.IsSuccess);
        Assert.Null(_shareService.ResolveActiveLinkByRawToken(created.RawToken));
        Assert.NotNull(_links.GetById(created.Link.Id)!.RevokedAtUtc);
    }

    [Fact]
    public void MaxLinkLifetime_CapsNeverExpire_WhenServerPolicyIsFinite()
    {
        var profile = _companyProfile.Get();
        profile.ExternalShare.MaxLinkLifetime = new LinkLifetimeDuration { Value = 7, Unit = LinkLifetimeUnit.Days };
        _companyProfile.Save(profile);

        var album = CreateTestAlbum("Capped Event");
        var created = CreateAlbumLink(album, neverExpires: true);
        Assert.NotNull(created.Link.ExpiresAtUtc);
        Assert.True(created.Link.ExpiresAtUtc!.Value <= DateTime.UtcNow.AddDays(7).AddMinutes(1));
    }

    [Fact]
    public void QrCodeService_GeneratesDeterministicSvgAndDataUri()
    {
        var qr = new Spokes_Server.Core.Services.UI.QrCodeService();
        Assert.Equal(string.Empty, qr.GenerateSvg("   "));
        Assert.Equal(string.Empty, qr.GenerateSvgDataUri(null));

        var svg = qr.GenerateSvg("https://acme.test/s/demo-token-123");
        Assert.Contains("<svg", svg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("</svg>", svg, StringComparison.OrdinalIgnoreCase);

        var dataUri = qr.GenerateSvgDataUri("https://acme.test/s/demo-token-123");
        Assert.StartsWith("data:image/svg+xml;base64,", dataUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevokeAlbumShareGrant_WipesWrappedEncryptedAlbumKeyFromPersistedGrant()
    {
        var album = CreateTestAlbum("Private Gallery");
        var created = CreateAlbumLink(album, isPublished: true, allowUploadsAfterPublish: false);

        var beforeRevoke = _links.GetById(created.Link.Id)!;
        Assert.False(string.IsNullOrWhiteSpace(beforeRevoke.GetSettings<AlbumShareSettings>().EncryptedAlbumKey));

        var revokeRes = await _shareService.RevokeGrantAsync(created.Link.Id, _owner);
        Assert.True(revokeRes.IsSuccess);

        var afterRevoke = _links.GetById(created.Link.Id)!;
        Assert.NotNull(afterRevoke.RevokedAtUtc);
        Assert.Null(afterRevoke.GetSettings<AlbumShareSettings>().EncryptedAlbumKey);
    }

    [Fact]
    public async Task UpdateGrantPasscode_AddChangeRemove_PersistsAcrossReload_PreservesUrl_AndRespectsSessionRevocationOption()
    {
        var album = CreateTestAlbum("Summer Picnic");
        var created = CreateAlbumLink(album, isPublished: false, passcode: null, useShortCode: false);
        var originalUrl = _shareService.RevealShareRelativeUrl(created.Link.Id, _owner);
        Assert.True(originalUrl.IsSuccess);
        Assert.False(created.Link.HasPasscode);

        // Guest A redeems before a passcode exists
        var guestARedeem = await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.21", "Alex Guest");
        Assert.True(guestARedeem.IsSuccess);

        // Non-owner cannot add a passcode
        var forbidden = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _otherMember, "party2026");
        Assert.False(forbidden.IsSuccess);
        Assert.Equal("FORBIDDEN", forbidden.Code);

        // Too short passcode rejected
        var tooShort = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, "123");
        Assert.False(tooShort.IsSuccess);
        Assert.Equal("INVALID_PASSCODE", tooShort.Code);

        // Add passcode while keeping existing guest sessions (default revokeExistingSessions: false)
        var added = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, "party2026", revokeExistingSessions: false);
        Assert.True(added.IsSuccess, added.ErrorMessage);
        Assert.True(added.Value!.HasPasscode);

        // Exact same share URL and token remain valid (printed QR codes stay valid)
        var afterUrl = _shareService.RevealShareRelativeUrl(created.Link.Id, _owner);
        Assert.Equal(originalUrl.Value, afterUrl.Value);

        // Existing Guest A session remains active and resumable
        Assert.NotNull(_shareService.TryResumeGuestSessionForLink(guestARedeem.Value!.RawSessionToken, added.Value));

        // New Guest B must supply the new passcode
        var missingPass = await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.22", "Guest B");
        Assert.False(missingPass.IsSuccess);
        Assert.Equal("INVALID_PASSCODE", missingPass.Code);

        var wrongPass = await _shareService.RedeemAsync(created.RawToken, "wrongpass", "198.51.100.22", "Guest B");
        Assert.False(wrongPass.IsSuccess);
        Assert.Equal("INVALID_PASSCODE", wrongPass.Code);

        var okPass = await _shareService.RedeemAsync(created.RawToken, "party2026", "198.51.100.22", "Guest B");
        Assert.True(okPass.IsSuccess);

        // Reload repository from disk to prove PasscodeHash was persisted
        await _disk.FlushAllAsync();
        var reloadedLinks = new ExternalShareLinkRepository(_disk, _config);
        var reloaded = reloadedLinks.GetById(created.Link.Id);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.HasPasscode);
        Assert.True(ExternalShareService.VerifyPasscode("party2026", reloaded.PasscodeHash!));

        // Change passcode WITH revokeExistingSessions: true -> revokes Guest A & Guest B with PasscodeChanged
        var revokedSessionIds = new List<string>();
        _shareService.OnGuestSessionRevoked += id => revokedSessionIds.Add(id);

        var changed = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, "newsecret99", revokeExistingSessions: true);
        Assert.True(changed.IsSuccess, changed.ErrorMessage);
        Assert.Contains(guestARedeem.Value.Session.Id, revokedSessionIds);
        Assert.Contains(okPass.Value!.Session.Id, revokedSessionIds);

        Assert.Null(_shareService.ValidateGuestSession(guestARedeem.Value.RawSessionToken));
        Assert.Null(_shareService.ValidateGuestSession(okPass.Value.RawSessionToken));
        Assert.Equal(
            Spokes_Server.Core.Security.ExternalShareRevocationReasons.PasscodeChanged,
            _sessions.GetById(guestARedeem.Value.Session.Id)?.RevocationReason);

        // Old passcode rejected; new passcode accepted
        var oldPassAttempt = await _shareService.RedeemAsync(created.RawToken, "party2026", "198.51.100.23", "Guest C");
        Assert.False(oldPassAttempt.IsSuccess);
        var newPassAttempt = await _shareService.RedeemAsync(created.RawToken, "newsecret99", "198.51.100.23", "Guest C");
        Assert.True(newPassAttempt.IsSuccess);

        // Remove passcode on secret link succeeds and persists
        Assert.True(_shareService.CanRemovePasscode(changed.Value));
        var removed = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, null);
        Assert.True(removed.IsSuccess, removed.ErrorMessage);
        Assert.False(removed.Value!.HasPasscode);

        var openAgain = await _shareService.RedeemAsync(created.RawToken, null, "198.51.100.24", "Guest D");
        Assert.True(openAgain.IsSuccess);

        await _disk.FlushAllAsync();
        var reloadedAfterRemove = new ExternalShareLinkRepository(_disk, _config).GetById(created.Link.Id);
        Assert.NotNull(reloadedAfterRemove);
        Assert.False(reloadedAfterRemove!.HasPasscode);
    }

    [Fact]
    public async Task UpdateGrantPasscode_BlocksRemovingPasscodeOnShortCodeAlbumLink_ButAllowsChangingIt()
    {
        var album = CreateTestAlbum("Short Code Gala");
        var created = CreateAlbumLink(album, isPublished: false, passcode: "init1234", useShortCode: true);
        Assert.True(created.Link.IsShortCode);
        Assert.False(_shareService.CanRemovePasscode(created.Link));

        var removeAttempt = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, null);
        Assert.False(removeAttempt.IsSuccess);
        Assert.Equal("SHORT_CODE_REQUIRES_PASSCODE", removeAttempt.Code);
        Assert.True(_links.GetById(created.Link.Id)!.HasPasscode);

        // Changing the passcode on a short-code link is permitted and clears prior failed-passcode lockouts
        for (int i = 0; i < 10; i++)
        {
            await _shareService.RedeemAsync(created.RawToken, "bad-guess", "198.51.100.99", "Brute");
        }
        var locked = await _shareService.RedeemAsync(created.RawToken, "init1234", "198.51.100.99", "Brute");
        Assert.Equal("PASSCODE_LOCKED", locked.Code);

        var rotated = await _shareService.UpdateGrantPasscodeAsync(created.Link.Id, _owner, "rotated5678");
        Assert.True(rotated.IsSuccess, rotated.ErrorMessage);

        var unlockedAfterRotate = await _shareService.RedeemAsync(created.RawToken, "rotated5678", "198.51.100.99", "Guest");
        Assert.True(unlockedAfterRotate.IsSuccess, unlockedAfterRotate.ErrorMessage);
    }

    [Fact]
    public async Task MemberEventFlow_LandingFastPath_BypassesPasscodeForActiveMembers_AndRejectsSuspendedOrAnonymous()
    {
        var album = CreateTestAlbum("Family Reunion");
        var created = CreateAlbumLink(album, isPublished: false, passcode: "secret1234", useShortCode: true);

        // Anonymous visitor gets no fast-path and requires passcode
        var anonLanding = await _shareService.ResolveLandingAsync(created.RawToken, authenticatedMember: null);
        Assert.NotNull(anonLanding);
        Assert.True(anonLanding!.RequiresPasscode);
        Assert.Null(anonLanding.MemberFastPathUrl);

        // Regular server member (NOT owner, NOT contributor, NOT in any shared channel) gets fast-path directly to /albums/event/{ShareId}
        var memberLanding = await _shareService.ResolveLandingAsync(created.RawToken, authenticatedMember: _otherMember);
        Assert.NotNull(memberLanding);
        Assert.Equal($"/albums/event/{created.Link.Id}", memberLanding!.MemberFastPathUrl);
        Assert.Equal(_otherMember.FullName, memberLanding.AuthenticatedMemberName);

        // Suspended member gets no member fast-path
        var suspended = new Employee
        {
            Id = "emp-suspended",
            FirstName = "Pat",
            LastName = "Suspended",
            Email = "pat@acme.test",
            IsActive = true,
            IsSuspended = true
        };
        _employees.Save(suspended);
        var suspendedLanding = await _shareService.ResolveLandingAsync(created.RawToken, authenticatedMember: suspended);
        Assert.NotNull(suspendedLanding);
        Assert.Null(suspendedLanding!.MemberFastPathUrl);
    }

    [Fact]
    public async Task MemberEventAlbumController_UploadsWithMemberAttribution_EnforcesCollectingIsolation_OwnDelete_PublishReveal_AndRevocation()
    {
        var album = CreateTestAlbum("Holiday Party");
        var created = CreateAlbumLink(album, isPublished: false, allowUploadsAfterPublish: false, passcode: "party99", maxGuestUploads: 3);

        // Guest uploads 1 photo
        var guestRedeem = await _shareService.RedeemAsync(created.RawToken, "party99", "198.51.100.40", "Sam Guest");
        Assert.True(guestRedeem.IsSuccess);
        var guestController = CreatePublicController(new ClaimsPrincipal(_shareService.BuildGuestIdentity(guestRedeem.Value!.Link, guestRedeem.Value.Session)));
        var guestUploadRes = await guestController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("guest.jpg", 64, 64) });
        var guestOk = Assert.IsType<OkObjectResult>(guestUploadRes);
        var guestMediaId = Assert.Single(Assert.IsAssignableFrom<List<PublicAlbumUploadResultDto>>(guestOk.Value)).MediaId;

        // Authenticated member (not a contributor) uploads 1 photo via MemberEventAlbumController without passcode
        var memberController = CreateMemberController(_otherMember);
        var memberUploadRes = await memberController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("member.jpg", 80, 60) });
        var memberOk = Assert.IsType<OkObjectResult>(memberUploadRes);
        var memberMediaId = Assert.Single(Assert.IsAssignableFrom<List<PublicAlbumUploadResultDto>>(memberOk.Value)).MediaId;

        // Verify disk persistence and real member attribution (IsGuestUpload == false, AddedByUserId == _otherMember.Id)
        await _disk.FlushAllAsync();
        var persistedAlbum = new AlbumRepository(_disk, _config).GetById(album.Id)!;
        var memberItem = persistedAlbum.Media.Single(m => m.Id == memberMediaId);
        Assert.Equal(_otherMember.Id, memberItem.AddedByUserId);
        Assert.Equal(created.Link.Id, memberItem.AddedByShareLinkId);
        Assert.Null(memberItem.AddedByGuestSessionId);
        Assert.False(memberItem.IsGuestUpload);

        // Collecting privacy: member can view their own photo, but gets 404 (no existence oracle) on the guest's photo
        var ownThumb = await memberController.GetMediaThumbnailAsync(created.Link.Id, memberMediaId, "sm");
        Assert.IsNotType<NotFoundResult>(ownThumb);
        var hiddenGuestThumb = await memberController.GetMediaThumbnailAsync(created.Link.Id, guestMediaId, "sm");
        Assert.IsType<NotFoundResult>(hiddenGuestThumb);

        // Member cannot delete the guest's photo
        var deleteOtherRes = await memberController.DeleteOwnMediaAsync(created.Link.Id, guestMediaId);
        Assert.IsType<NotFoundResult>(deleteOtherRes);

        // Quota enforcement (maxGuestUploads = 3; currently 2 items exist, uploading 2 more must fail)
        var overQuotaRes = await memberController.UploadMediaAsync(
            created.Link.Id,
            new FormFileCollection
            {
                CreateSyntheticJpegFormFile("extra1.jpg", 40, 40),
                CreateSyntheticJpegFormFile("extra2.jpg", 40, 40)
            });
        var overQuotaObj = Assert.IsType<ObjectResult>(overQuotaRes);
        Assert.Equal(StatusCodes.Status403Forbidden, overQuotaObj.StatusCode);

        // Member can delete their own upload while Collecting
        var deleteOwnRes = await memberController.DeleteOwnMediaAsync(created.Link.Id, memberMediaId);
        Assert.IsType<OkObjectResult>(deleteOwnRes);
        Assert.DoesNotContain(_albums.GetById(album.Id)!.Media, m => m.Id == memberMediaId);

        // Re-upload one member photo, then Publish (which locks late uploads by default)
        var memberUpload2Res = await memberController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("member2.jpg", 80, 60) });
        var member2Id = Assert.Single(Assert.IsAssignableFrom<List<PublicAlbumUploadResultDto>>(Assert.IsType<OkObjectResult>(memberUpload2Res).Value)).MediaId;

        var publishRes = _shareService.UpdateGrantSettings(created.Link.Id, _owner, l =>
        {
            var s = l.GetSettings<AlbumShareSettings>();
            s.IsPublished = true;
            s.AllowUploadsAfterPublish = false;
            l.SetSettings(s);
        });
        Assert.True(publishRes.IsSuccess);

        // Once Published, member can view the guest's photo
        var revealedGuestThumb = await memberController.GetMediaThumbnailAsync(created.Link.Id, guestMediaId, "sm");
        Assert.IsNotType<NotFoundResult>(revealedGuestThumb);

        // Uploads & deletes are locked when Published with AllowUploadsAfterPublish = false
        var blockedUpload = await memberController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("late.jpg", 40, 40) });
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(blockedUpload).StatusCode);
        var blockedDelete = await memberController.DeleteOwnMediaAsync(created.Link.Id, member2Id);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(blockedDelete).StatusCode);

        // Revoking the link immediately fail-closes member access
        var revokeRes = await _shareService.RevokeGrantAsync(created.Link.Id, _owner);
        Assert.True(revokeRes.IsSuccess);
        var revokedMedia = await memberController.GetMediaThumbnailAsync(created.Link.Id, guestMediaId, "sm");
        Assert.IsType<NotFoundResult>(revokedMedia);
    }

    [Fact]
    public void AlbumUploaderDisplayHelper_ResolvesMemberAndGuestAttribution_RespectsAvatarPrivacy_AndDetectsMultiUploaderAlbums()
    {
        var ownerWithAvatar = new Employee
        {
            Id = "emp-a",
            FirstName = "Alex",
            LastName = "Tremblay",
            ProfileColor = "#3949AB",
            AvatarFile = "avatar.png",
            AvatarVersion = 3
        };
        var member2 = new Employee
        {
            Id = "emp-b",
            FirstName = "Sophie",
            LastName = "Martin",
            ProfileColor = "#00897B"
        };

        var soloAlbumMedia = new List<AlbumMedia>
        {
            new() { Id = "m1", AddedByUserId = ownerWithAvatar.Id },
            new() { Id = "m2", AddedByUserId = ownerWithAvatar.Id }
        };
        Assert.False(Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.HasMultipleDistinctUploaders(soloAlbumMedia));

        var multiAlbumMedia = new List<AlbumMedia>
        {
            new() { Id = "m1", AddedByUserId = ownerWithAvatar.Id },
            new() { Id = "m2", AddedByGuestSessionId = "gs-1", AddedByGuestName = "Jordan" }
        };
        Assert.True(Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.HasMultipleDistinctUploaders(multiAlbumMedia));

        // Authenticated member view includes member avatar URL and appends "(Guest)" for guest uploads
        var memberViewOfOwner = Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.Resolve(
            multiAlbumMedia[0],
            currentMember: member2,
            currentGuestSessionId: null,
            resolveDiscoverableEmployee: id => id == ownerWithAvatar.Id ? ownerWithAvatar : null,
            includeMemberAvatarUrl: true,
            youLabel: "You",
            guestLabel: "Guest");
        Assert.NotNull(memberViewOfOwner);
        Assert.Equal("Alex Tremblay", memberViewOfOwner!.DisplayName);
        Assert.Equal("/spokesapi/Media/Avatar/emp-a?v=3", memberViewOfOwner.AvatarUrl);
        Assert.False(memberViewOfOwner.IsGuest);

        var memberViewOfGuest = Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.Resolve(
            multiAlbumMedia[1],
            currentMember: member2,
            currentGuestSessionId: null,
            resolveDiscoverableEmployee: _ => null,
            includeMemberAvatarUrl: true,
            youLabel: "You",
            guestLabel: "Guest");
        Assert.NotNull(memberViewOfGuest);
        Assert.Equal("Jordan (Guest)", memberViewOfGuest!.DisplayName);
        Assert.Null(memberViewOfGuest.AvatarUrl);
        Assert.True(memberViewOfGuest.IsGuest);

        // External guest view MUST NOT leak internal /spokesapi/Media/Avatar URLs
        var guestViewOfOwner = Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.Resolve(
            multiAlbumMedia[0],
            currentMember: null,
            currentGuestSessionId: "gs-1",
            resolveDiscoverableEmployee: id => id == ownerWithAvatar.Id ? ownerWithAvatar : null,
            includeMemberAvatarUrl: false,
            youLabel: "You",
            guestLabel: "Guest");
        Assert.NotNull(guestViewOfOwner);
        Assert.Equal("Alex Tremblay", guestViewOfOwner!.DisplayName);
        Assert.Null(guestViewOfOwner.AvatarUrl);
        Assert.Equal("AT", guestViewOfOwner.Initials);

        // Guest viewing their own upload sees "You"
        var guestViewOfSelf = Spokes_Server.Core.Helpers.AlbumUploaderDisplayHelper.Resolve(
            multiAlbumMedia[1],
            currentMember: null,
            currentGuestSessionId: "gs-1",
            resolveDiscoverableEmployee: _ => null,
            includeMemberAvatarUrl: false,
            youLabel: "You",
            guestLabel: "Guest");
        Assert.NotNull(guestViewOfSelf);
        Assert.Equal("You", guestViewOfSelf!.DisplayName);
        Assert.True(guestViewOfSelf.IsCurrentUser);
    }

    [Fact]
    public async Task EventAlbumChatMention_FormatsPreview_AllowsOwnerPostWithoutExposingCollectingAlbum_AndBlocksForgingByNonOwner()
    {
        var album = CreateTestAlbum("Winter Gala");
        var created = CreateAlbumLink(album, isPublished: false, passcode: "gala2026");

        var tag = ChatEntityTagHelper.FormatTag("eventalbum", created.Link.Id, album.Title);
        Assert.Equal($"#[Winter Gala](eventalbum:{created.Link.Id})", tag);
        Assert.Equal("📸 Winter Gala", ChatPreviewFormatter.FormatPreviewContent(tag));

        var channel = new ChatChannel
        {
            Id = "ch-gala",
            Name = "Events",
            ChannelType = ChatChannelType.General,
            IsEncrypted = false
        };
        _channels.Save(channel);

        var messagesRepo = new ChatMessageRepository(_disk, _config, _companyProfile);
        var readStatesRepo = new ChatReadStateRepository(_disk, _config, _companyProfile);
        var commCtxWithMessages = new CommunicationContext(_channels, null!, messagesRepo, readStatesRepo, null!, _albums, _companyProfile);
        var chatAuth = new Mock<IChatAuthorizationService>();
        chatAuth.Setup(a => a.CanUserAccessChannel(It.IsAny<ChatChannel>(), It.IsAny<Employee>())).Returns(true);
        chatAuth.Setup(a => a.CanUserPostToChannel(It.IsAny<ChatChannel>(), It.IsAny<Employee>())).Returns(true);
        var moderation = new Mock<IContentModerationService>();
        moderation.Setup(m => m.EvaluateTextAsync(It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((false, string.Empty, TextModerationAction.Sanitize));

        var chatService = new ChatService(
            commCtxWithMessages,
            _hrContext,
            new ChatStateService(),
            new Mock<Spokes_Server.Core.Services.Communication.Notifications.Routing.INotificationRoutingService>().Object,
            new Spokes_Server.Core.Services.Communication.Presence.PresenceStateService(new Spokes_Server.Core.Services.Communication.Voice.VoiceStateService()),
            _fileService,
            moderation.Object,
            _albumService,
            NullLogger<ChatService>.Instance,
            chatAuth: chatAuth.Object,
            crypto: _crypto,
            externalShareService: _shareService);

        // 1. Owner posts event album card to chat -> persists MentionedEventAlbumShareIds, does NOT share album with channel
        var ownerPost = await chatService.SendMessageAsync(new SendMessageOptions
        {
            ChannelId = channel.Id,
            SenderId = _owner.Id,
            Content = $"Drop your photos here!\n{tag}"
        });
        Assert.True(ownerPost.IsSuccess, ownerPost.ErrorMessage);
        Assert.Contains(created.Link.Id, ownerPost.Value!.MentionedEventAlbumShareIds);

        await _disk.FlushAllAsync();
        var msgJsonPath = Path.Combine(_tempDir, "chat", channel.Id, "messages", $"{ownerPost.Value.Id}.json");
        Assert.True(File.Exists(msgJsonPath), $"Expected persisted message file at {msgJsonPath}");
        var reloadedMsg = JsonSerializer.Deserialize<ChatMessage>(await File.ReadAllTextAsync(msgJsonPath));
        Assert.NotNull(reloadedMsg);
        Assert.Contains(created.Link.Id, reloadedMsg!.MentionedEventAlbumShareIds);
        Assert.DoesNotContain(channel.Id, _albums.GetById(album.Id)!.SharedWithChannelIds);

        // 2. Non-owner trying to forge an eventalbum tag for someone else's link gets the mention stripped
        var forgedPost = await chatService.SendMessageAsync(new SendMessageOptions
        {
            ChannelId = channel.Id,
            SenderId = _otherMember.Id,
            Content = tag
        });
        Assert.True(forgedPost.IsSuccess, forgedPost.ErrorMessage);
        Assert.Empty(forgedPost.Value!.MentionedEventAlbumShareIds);
    }

    [Fact]
    public async Task PublishedAlbumZipDownload_StreamsValidDecryptedZipWithDeduplicatedNames_BlocksCollecting_AndEnforcesPerClientRateLimit()
    {
        // Use an encrypted album (with key wrapped in the share link) to verify on-the-fly AES decryption into the ZIP stream.
        var album = CreateTestAlbum("Summer BBQ / 2026");
        var plainKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        album.IsEncrypted = true;
        _albums.Save(album);

        var created = CreateAlbumLink(album, isPublished: false, passcode: "bbq2026", plainAlbumKeyOverride: plainKey);

        // Guest uploads IMG_0001.jpg
        var guestRedeem = await _shareService.RedeemAsync(created.RawToken, "bbq2026", "198.51.100.77", "Jordan Guest");
        Assert.True(guestRedeem.IsSuccess);
        var guestController = CreatePublicController(new ClaimsPrincipal(_shareService.BuildGuestIdentity(guestRedeem.Value!.Link, guestRedeem.Value.Session)));
        var guestUploadRes = await guestController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("IMG_0001.jpg", 64, 48) });
        Assert.IsType<OkObjectResult>(guestUploadRes);

        // Authenticated member uploads another file with the exact same filename (IMG_0001.jpg)
        var memberController = CreateMemberController(_otherMember);
        var memberUploadRes = await memberController.UploadMediaAsync(created.Link.Id, new FormFileCollection { CreateSyntheticJpegFormFile("IMG_0001.jpg", 80, 60) });
        Assert.IsType<OkObjectResult>(memberUploadRes);

        // 1. Fail-closed while Collecting: both guest & member ZIP downloads return 404 and do NOT consume rate-limit slots
        guestController.HttpContext.Response.Body = new MemoryStream();
        Assert.IsType<NotFoundResult>(await guestController.DownloadPublishedAlbumZipAsync(created.Link.Id));
        memberController.HttpContext.Response.Body = new MemoryStream();
        Assert.IsType<NotFoundResult>(await memberController.DownloadPublishedAlbumZipAsync(created.Link.Id));

        // Publish the album
        var publishRes = _shareService.UpdateGrantSettings(created.Link.Id, _owner, l =>
        {
            var s = l.GetSettings<AlbumShareSettings>();
            s.IsPublished = true;
            l.SetSettings(s);
        });
        Assert.True(publishRes.IsSuccess);

        // 2. Guest Download #1 succeeds and yields a valid decrypted ZIP with deduplicated filenames
        var guestZip1Stream = new MemoryStream();
        guestController.HttpContext.Response.Body = guestZip1Stream;
        guestController.HttpContext.Response.Headers.Clear();
        var guestDl1 = await guestController.DownloadPublishedAlbumZipAsync(created.Link.Id);
        Assert.IsType<EmptyResult>(guestDl1);
        Assert.Equal("application/zip", guestController.HttpContext.Response.ContentType);
        Assert.Contains("attachment", guestController.HttpContext.Response.Headers.ContentDisposition.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".zip", guestController.HttpContext.Response.Headers.ContentDisposition.ToString(), StringComparison.OrdinalIgnoreCase);

        guestZip1Stream.Position = 0;
        using (var archive = new ZipArchive(guestZip1Stream, ZipArchiveMode.Read))
        {
            Assert.Equal(2, archive.Entries.Count);
            var entryNames = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
            Assert.Equal(["IMG_0001 (2).jpg", "IMG_0001.jpg"], entryNames);

            foreach (var entry in archive.Entries)
            {
                using var es = entry.Open();
                using var copy = new MemoryStream();
                await es.CopyToAsync(copy);
                var bytes = copy.ToArray();
                Assert.True(bytes.Length > 32);
                // JPEG magic bytes confirm AES decryption succeeded before ZIP writing
                Assert.Equal(0xFF, bytes[0]);
                Assert.Equal(0xD8, bytes[1]);
                Assert.Equal(0xFF, bytes[2]);
            }
        }

        // 3. Guest Download #2 succeeds (limit is 2/min per client)
        guestController.HttpContext.Response.Body = new MemoryStream();
        guestController.HttpContext.Response.Headers.Clear();
        Assert.IsType<EmptyResult>(await guestController.DownloadPublishedAlbumZipAsync(created.Link.Id));

        // 4. Guest Download #3 within the same minute is rate-limited (429 + Retry-After header)
        guestController.HttpContext.Response.Body = new MemoryStream();
        guestController.HttpContext.Response.Headers.Clear();
        var guestDl3 = await guestController.DownloadPublishedAlbumZipAsync(created.Link.Id);
        var guestRateLimitObj = Assert.IsType<ObjectResult>(guestDl3);
        Assert.Equal(StatusCodes.Status429TooManyRequests, guestRateLimitObj.StatusCode);
        Assert.True(int.TryParse(guestController.HttpContext.Response.Headers.RetryAfter.ToString(), out var guestRetryAfter) && guestRetryAfter >= 1);

        // 5. Member (separate client) is NOT affected by guest's rate limit and gets their own 2/min quota
        var memberZip1Stream = new MemoryStream();
        memberController.HttpContext.Response.Body = memberZip1Stream;
        memberController.HttpContext.Response.Headers.Clear();
        Assert.IsType<EmptyResult>(await memberController.DownloadPublishedAlbumZipAsync(created.Link.Id));
        memberZip1Stream.Position = 0;
        using (var archive = new ZipArchive(memberZip1Stream, ZipArchiveMode.Read))
        {
            Assert.Equal(2, archive.Entries.Count);
        }

        memberController.HttpContext.Response.Body = new MemoryStream();
        memberController.HttpContext.Response.Headers.Clear();
        Assert.IsType<EmptyResult>(await memberController.DownloadPublishedAlbumZipAsync(created.Link.Id));

        memberController.HttpContext.Response.Body = new MemoryStream();
        memberController.HttpContext.Response.Headers.Clear();
        var memberDl3 = await memberController.DownloadPublishedAlbumZipAsync(created.Link.Id);
        var memberRateLimitObj = Assert.IsType<ObjectResult>(memberDl3);
        Assert.Equal(StatusCodes.Status429TooManyRequests, memberRateLimitObj.StatusCode);
        Assert.True(int.TryParse(memberController.HttpContext.Response.Headers.RetryAfter.ToString(), out var memberRetryAfter) && memberRetryAfter >= 1);

        // 6. Revoking the share link immediately blocks ZIP downloads
        Assert.True((await _shareService.RevokeGrantAsync(created.Link.Id, _owner)).IsSuccess);
        memberController.HttpContext.Response.Body = new MemoryStream();
        Assert.IsType<NotFoundResult>(await memberController.DownloadPublishedAlbumZipAsync(created.Link.Id));
    }

    [Fact]
    public void ZipDownloadHelpers_EnforceSlidingWindowExpiry_ConcurrentFencing_AndSafeFilenames()
    {
        var key = $"test-zip-client:{Guid.NewGuid():N}";
        var t0 = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

        // Acquire slot 1 and verify concurrent download fencing blocks a simultaneous second stream
        var slot1 = EventAlbumMediaService.TryAcquireZipDownloadSlot(key, t0);
        Assert.True(slot1.Allowed);

        var concurrent = EventAlbumMediaService.TryAcquireZipDownloadSlot(key, t0.AddSeconds(1));
        Assert.False(concurrent.Allowed);
        Assert.True(concurrent.AlreadyInProgress);

        EventAlbumMediaService.ReleaseActiveZipDownload(key);

        // Acquire slot 2 at t0 + 10s
        var slot2 = EventAlbumMediaService.TryAcquireZipDownloadSlot(key, t0.AddSeconds(10));
        Assert.True(slot2.Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(key);

        // Slot 3 at t0 + 20s must be blocked with ~40s retry-after (until t0 + 60s expires)
        var blocked = EventAlbumMediaService.GetZipDownloadRateStatus(key, t0.AddSeconds(20));
        Assert.False(blocked.Allowed);
        Assert.False(blocked.AlreadyInProgress);
        Assert.Equal(40, blocked.RetryAfterSeconds);

        // At t0 + 61s, slot 1 has expired so a new download is permitted
        var slot3 = EventAlbumMediaService.TryAcquireZipDownloadSlot(key, t0.AddSeconds(61));
        Assert.True(slot3.Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(key);

        // Browser/WebView download-manager handoff coalescing: at most 1 immediate retry for the same attempt ID within 3s
        var handoffKey = $"test-zip-handoff:{Guid.NewGuid():N}";
        var attempt1 = "attempt000000001";
        var attempt2 = "attempt000000002";
        var attempt3 = "attempt000000003";

        Assert.True(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0, attempt1).Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(handoffKey);
        // Immediate handoff retry for attempt1 does not double-charge quota
        Assert.True(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0.AddMilliseconds(200), attempt1).Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(handoffKey);
        // Second logical download (attempt2) succeeds + its own single handoff retry succeeds
        Assert.True(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0.AddSeconds(5), attempt2).Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(handoffKey);
        Assert.True(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0.AddSeconds(5.2), attempt2).Allowed);
        EventAlbumMediaService.ReleaseActiveZipDownload(handoffKey);
        // Third logical download (attempt3) OR a second retry of attempt2 within 1 min MUST be blocked!
        Assert.False(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0.AddSeconds(5.5), attempt2).Allowed);
        Assert.False(EventAlbumMediaService.TryAcquireZipDownloadSlot(handoffKey, t0.AddSeconds(10), attempt3).Allowed);

        // Filename sanitization & ZipSlip protection
        Assert.Equal("Event-Album.zip", EventAlbumMediaService.BuildZipDownloadFileName("   "));
        Assert.Equal("Summer BBQ.zip", EventAlbumMediaService.BuildZipDownloadFileName("  Summer   BBQ  "));
        Assert.Equal("party.zip", EventAlbumMediaService.BuildZipDownloadFileName("../secret/party"));

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("evil.jpg", EventAlbumMediaService.BuildUniqueZipEntryName("../../evil.jpg", 1, used));
        Assert.Equal("EVIL (2).jpg", EventAlbumMediaService.BuildUniqueZipEntryName("EVIL.jpg", 2, used));
        Assert.Equal("evil (3).jpg", EventAlbumMediaService.BuildUniqueZipEntryName("evil.jpg", 3, used));
    }

    [Fact]
    public void ExternalShareConfig_LegacyCompanyJsonWithoutAlbumKey_DefaultsAlbumEnabledAndHonorsExplicitDisable()
    {
        var legacyJson = """{"Enabled":true,"EnabledResourceTypes":{"meeting":true}}""";
        var config = System.Text.Json.JsonSerializer.Deserialize<ExternalShareConfig>(legacyJson)!;

        Assert.True(config.IsResourceTypeSwitchEnabled(ExternalShareCapabilities.ResourceTypeAlbum));
        Assert.True(config.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeAlbum));
        Assert.True(config.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeMeeting));

        // Explicit opt-out is strictly honored
        config.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeAlbum] = false;
        Assert.False(config.IsResourceTypeSwitchEnabled(ExternalShareCapabilities.ResourceTypeAlbum));
        Assert.False(config.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeAlbum));

        // Global kill switch disables IsResourceTypeEnabled while preserving per-resource switch state
        config.EnabledResourceTypes[ExternalShareCapabilities.ResourceTypeAlbum] = true;
        config.Enabled = false;
        Assert.True(config.IsResourceTypeSwitchEnabled(ExternalShareCapabilities.ResourceTypeAlbum));
        Assert.False(config.IsResourceTypeEnabled(ExternalShareCapabilities.ResourceTypeAlbum));
    }
}
