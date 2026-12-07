using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;
using Spokes_Server.Tests.Helpers;

namespace Spokes_Server.Tests.Controllers;

public class FileControllerAttachmentTests : TestDataTestBase
{
    private readonly Mock<IConfiguration> _mockConfig;
    private readonly ChatChannelRepository _channelsRepo;
    private readonly EmployeeRepository _employeeRepo;
    private readonly OpenIdAccountRepository _openIdAccountRepo;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly AlbumRepository _albums;
    private readonly DeviceSessionRepository _deviceSessions;
    private readonly UserService _userService;
    private readonly List<IFileAccessProvider> _providers;
    private readonly Employee _defaultUser;
    private readonly FileController _controller;
    private readonly IServiceProvider _serviceProvider;
    private readonly FileTokenService _fileTokenService;
    private readonly ScopedKeystoreService _keystore;
    private readonly CryptoService _defaultCrypto;

    public FileControllerAttachmentTests()
    {
        _mockConfig = new Mock<IConfiguration>();
        _mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        _mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var mockLogger = new Mock<ILogger<DiskPersistenceService>>();
        var writer = new DiskPersistenceService(mockLogger.Object);

        _channelsRepo = new ChatChannelRepository(writer, _mockConfig.Object);
        _employeeRepo = new EmployeeRepository(writer, _mockConfig.Object);
        _openIdAccountRepo = new OpenIdAccountRepository(writer, _mockConfig.Object);
        _companyProfiles = new CompanyProfileRepository(writer, _mockConfig.Object);
        _companyProfiles.Save(new CompanyProfile { Edition = "Family" });
        _albums = new AlbumRepository(writer, _mockConfig.Object);
        _deviceSessions = new DeviceSessionRepository(writer, _mockConfig.Object);
        _chatAuth = new ChatAuthorizationService(
            new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channelsRepo, null!, null!, null!, null!, _albums, null!, null!, null!, null!),
            new Spokes_Server.Aggregate.Contexts.HrContext(_employeeRepo, new Spokes_Server.Core.Data.Repositories.HR.TeamRepository(writer, _mockConfig.Object), null!));

        var mockAuthStateProvider = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        _userService = new UserService(
            mockAuthStateProvider.Object,
            new Spokes_Server.Aggregate.Contexts.HrContext(_employeeRepo, null!, null!),
            new Spokes_Server.Aggregate.Contexts.CoreContext(_companyProfiles, _openIdAccountRepo, null!, null!, null!, null!));

        // Setup DI services for DataProtection and Keystore
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(_mockConfig.Object);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddMemoryCache();
        services.AddSingleton<FileTokenService>();
        _serviceProvider = services.BuildServiceProvider();

        _fileTokenService = _serviceProvider.GetRequiredService<FileTokenService>();
        var dataProtectionProvider = _serviceProvider.GetRequiredService<IDataProtectionProvider>();
        _keystore = new ScopedKeystoreService(dataProtectionProvider);
        _defaultCrypto = new CryptoService();

        // Seed default active user (user1)
        _defaultUser = new Employee
        {
            Id = "user1",
            FirstName = "Test",
            LastName = "User",
            IsActive = true,
            IsSuspended = false,
            IsBanned = false,
            IsAdmin = false,
            Permissions = [AppPermissions.Chat.Use]
        };
        _employeeRepo.Save(_defaultUser);
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-user1", Sub = "user1", LinkedEmployeeId = "user1" });

        // Seed other test employees
        _employeeRepo.Save(new Employee { Id = "user2", FirstName = "Second", LastName = "User", IsActive = true });
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-user2", Sub = "user2", LinkedEmployeeId = "user2" });

        _employeeRepo.Save(new Employee { Id = "admin1", FirstName = "Admin", LastName = "User", IsActive = true, IsAdmin = true });
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-admin1", Sub = "admin1", LinkedEmployeeId = "admin1" });

        _employeeRepo.Save(new Employee { Id = "inactive1", FirstName = "Inactive", LastName = "User", IsActive = false });
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-inactive1", Sub = "inactive1", LinkedEmployeeId = "inactive1" });

        _employeeRepo.Save(new Employee { Id = "suspended1", FirstName = "Suspended", LastName = "User", IsActive = true, IsSuspended = true, Permissions = [AppPermissions.Chat.Use] });
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-suspended1", Sub = "suspended1", LinkedEmployeeId = "suspended1" });

        _employeeRepo.Save(new Employee { Id = "banned1", FirstName = "Banned", LastName = "User", IsActive = true, IsBanned = true });
        _openIdAccountRepo.Save(new OpenIdAccount { Id = "link-banned1", Sub = "banned1", LinkedEmployeeId = "banned1" });

        // Default chat provider setup
        var chatProvider = new ChatFileAccessProvider(_chatAuth, _channelsRepo);
        _providers = new List<IFileAccessProvider> { chatProvider };

        _controller = CreateController();
    }

    private readonly ChatAuthorizationService _chatAuth;

    private FileController CreateController(
        IEnumerable<IFileAccessProvider>? providers = null,
        ClaimsPrincipal? principal = null,
        Dictionary<string, StringValues>? query = null,
        ICryptoService? crypto = null)
    {
        var activeCrypto = crypto ?? _defaultCrypto;
        var fileService = new FileService(_mockConfig.Object, NullLogger<FileService>.Instance, activeCrypto);
        var db = TestDatabaseFactory.Create(_deviceSessions, _employeeRepo);
        var escrow = new ServerEscrowService(db.CompanyProfile, db.ServerConfigs, activeCrypto);
        var imageService = new ImageProcessingService();
        var albumService = new AlbumService(new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channelsRepo, null!, null!, null!, null!, _albums, null!, null!, null!, null!), new Spokes_Server.Aggregate.Contexts.HrContext(_employeeRepo, null!, null!), activeCrypto, escrow, _chatAuth);
        var keyResolvers = new IFileKeyResolver[]
        {
            new ChatFileKeyResolver(_channelsRepo, _keystore, activeCrypto),
            new AlbumFileKeyResolver(_albums, albumService, _keystore)
        };
        var fileAuthService = new FileAuthorizationService(
            providers ?? _providers,
            keyResolvers,
            _companyProfiles);

        var controller = new FileController(
            fileService,
            fileAuthService,
            _companyProfiles,
            new Mock<ILogger<FileController>>().Object,
            _userService,
            imageService,
            _channelsRepo,
            fileTokenService: _fileTokenService,
            config: _mockConfig.Object);

        var httpContext = new DefaultHttpContext
        {
            User = principal ?? CreateClaimsPrincipal(_defaultUser.Id),
            RequestServices = _serviceProvider
        };

        if (query != null && query.Count > 0)
        {
            httpContext.Request.Query = new QueryCollection(query);
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return controller;
    }

    private static ClaimsPrincipal CreateClaimsPrincipal(string employeeId)
    {
        return new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, employeeId),
            new Claim("sub", employeeId),
            new Claim("EmployeeId", employeeId),
            new Claim("SessionId", $"sess-{employeeId}")
        }, "mock"));
    }

    private string ChatToken(string channelId, string fileName, string userId = "user1", bool isThumbnail = false)
        => _fileTokenService.GenerateAccessToken("chat", channelId, fileName, null, userId, $"sess-{userId}", isThumbnail: isThumbnail);

    private string CreateChannelAttachment(string channelId, string fileName, string content = "file-content")
    {
        var dir = Path.Combine(_testDataPath, "Attachments", channelId);
        Directory.CreateDirectory(dir);
        var fullPath = Path.Combine(dir, fileName);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    // =========================================================================
    // GetAttachment & Path Parameter Validation (Path Traversal Rejection)
    // =========================================================================

    [Theory]
    [InlineData(null, "valid.png")]
    [InlineData("", "valid.png")]
    [InlineData("   ", "valid.png")]
    [InlineData("..", "valid.png")]
    [InlineData("../secret", "valid.png")]
    [InlineData("chan/..", "valid.png")]
    [InlineData("chan..nel", "valid.png")]
    [InlineData("chan\0nel", "valid.png")]
    [InlineData("chan:nel", "valid.png")]
    [InlineData("chan<nel", "valid.png")]
    [InlineData("chan1", null)]
    [InlineData("chan1", "")]
    [InlineData("chan1", "   ")]
    [InlineData("chan1", "..")]
    [InlineData("chan1", "../secret.txt")]
    [InlineData("chan1", "dir/../file.png")]
    [InlineData("chan1", "file..png")]
    [InlineData("chan1", "file\0name.png")]
    [InlineData("chan1", "file:name.png")]
    [InlineData("chan1", "file<name.png")]
    public async Task GetAttachment_InvalidPathParameters_ReturnsBadRequest(string? channelId, string? fileName)
    {
        var result = await _controller.GetFile("chat", channelId!, fileName!);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var spokesResult = Assert.IsType<SpokesResult>(badRequest.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Invalid path parameters", spokesResult.ErrorMessage);
    }

    // =========================================================================
    // GetAttachment & Authentication / User State Validation
    // =========================================================================

    [Fact]
    public async Task GetAttachment_UserNotAuthenticated_ReturnsUnauthorized()
    {
        var unauthController = CreateController(principal: new ClaimsPrincipal(new ClaimsIdentity()));
        var result = await unauthController.GetFile("chat", "chan1", "file.png");
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GetAttachment_EmployeeNotFound_ReturnsUnauthorized()
    {
        var unknownUserController = CreateController(principal: CreateClaimsPrincipal("nonexistent-emp"));
        var result = await unknownUserController.GetFile("chat", "chan1", "file.png");
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GetAttachment_UserIsInactive_ReturnsUnauthorized()
    {
        var inactiveController = CreateController(principal: CreateClaimsPrincipal("inactive1"));
        var result = await inactiveController.GetFile("chat", "chan1", "file.png");
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GetAttachment_UserIsSuspended_AllowsReadOnlyDownload()
    {
        var channel = new ChatChannel
        {
            Id = "chan-suspended-read",
            ChannelType = ChatChannelType.General,
            ParticipantIds = new List<string> { "suspended1" }
        };
        _channelsRepo.Save(channel);
        var fullPath = CreateChannelAttachment("chan-suspended-read", "file.png");

        var suspendedController = CreateController(principal: CreateClaimsPrincipal("suspended1"));
        var result = await suspendedController.GetFile("chat", "chan-suspended-read", "file.png", ChatToken("chan-suspended-read", "file.png", "suspended1"));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(fullPath, fileResult.FileName);
    }

    [Fact]
    public async Task GetAttachment_UserIsBanned_ReturnsUnauthorized()
    {
        var bannedController = CreateController(principal: CreateClaimsPrincipal("banned1"));
        var result = await bannedController.GetFile("chat", "chan1", "file.png");
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    // =========================================================================
    // GetAttachment & Channel Validation / Authorization
    // =========================================================================

    [Fact]
    public async Task GetAttachment_ChannelDoesNotExist_ReturnsNotFound()
    {
        var result = await _controller.GetFile("chat", "invalid-channel", "file.png", ChatToken("invalid-channel", "file.png"));
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var spokesResult = Assert.IsType<SpokesResult>(notFound.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Channel not found", spokesResult.ErrorMessage);
    }

    [Fact]
    public async Task GetAttachment_ChatProviderDeniesAccess_ReturnsForbid()
    {
        var channel = new ChatChannel
        {
            Id = "chan-provider-deny",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user2", "user3" }
        };
        _channelsRepo.Save(channel);

        var mockProvider = new Mock<IFileAccessProvider>();
        mockProvider.Setup(p => p.Category).Returns("chat");
        mockProvider.Setup(p => p.CanAccess(It.IsAny<Employee>(), channel.Id)).Returns(false);

        var controller = CreateController(providers: new[] { mockProvider.Object });
        var result = await controller.GetFile("chat", channel.Id, "file.png", ChatToken(channel.Id, "file.png"));
        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
        var payload = Assert.IsType<SpokesResult>(forbidden.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GetAttachment_ChatProviderGrantsAccess_ReturnsPhysicalFile()
    {
        var channel = new ChatChannel
        {
            Id = "chan-provider-allow",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, "doc.pdf");

        var mockProvider = new Mock<IFileAccessProvider>();
        mockProvider.Setup(p => p.Category).Returns("chat");
        mockProvider.Setup(p => p.CanAccess(It.IsAny<Employee>(), channel.Id)).Returns(true);

        var controller = CreateController(providers: new[] { mockProvider.Object });
        var result = await controller.GetFile("chat", channel.Id, "doc.pdf", ChatToken(channel.Id, "doc.pdf"));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal("application/pdf", fileResult.ContentType);
    }

    [Fact]
    public async Task GetAttachment_WhenNoChatProviderRegistered_FailsClosedWithBadRequest()
    {
        var channel = new ChatChannel
        {
            Id = "chan-no-provider-private",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user1", "user2" }
        };
        _channelsRepo.Save(channel);

        var controller = CreateController(providers: Array.Empty<IFileAccessProvider>());
        var result = await controller.GetFile("chat", channel.Id, "file.png", ChatToken(channel.Id, "file.png"));
        Assert.IsType<BadRequestObjectResult>(result);
    }

    // =========================================================================
    // GetAttachment & File Serving (Inline vs Forced Download / MIME Types)
    // =========================================================================

    [Fact]
    public async Task GetAttachment_FileDoesNotExist_ReturnsNotFound()
    {
        var channel = new ChatChannel
        {
            Id = "chan-file-missing",
            ChannelType = ChatChannelType.General,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        var result = await _controller.GetFile("chat", channel.Id, "missing.png", ChatToken(channel.Id, "missing.png"));
        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Theory]
    [InlineData("image.png", "image/png")]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("photo.jpeg", "image/jpeg")]
    [InlineData("anim.gif", "image/gif")]
    [InlineData("vector.webp", "image/webp")]
    [InlineData("drawing.bmp", "image/bmp")]
    [InlineData("document.pdf", "application/pdf")]
    public async Task GetAttachment_SafeInlineContentType_ServesInline(string fileName, string expectedContentType)
    {
        var channel = new ChatChannel { Id = "chan-inline", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, fileName);

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, fileName, ChatToken(channel.Id, fileName));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.Equal(expectedContentType, fileResult.ContentType);
        Assert.True(string.IsNullOrEmpty(fileResult.FileDownloadName));

        var disposition = controller.Response.Headers.ContentDisposition.ToString();
        Assert.Contains("inline;", disposition);
        Assert.Contains($"filename=\"{fileName}\"", disposition);
        Assert.Contains($"filename*=UTF-8''{Uri.EscapeDataString(fileName)}", disposition);
    }

    [Fact]
    public async Task GetAttachment_NonAsciiFileName_SetsAsciiSafeAndRfc5987ContentDisposition()
    {
        var channel = new ChatChannel { Id = "chan-unicode", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        var unicodeFileName = "résumé.pdf";
        CreateChannelAttachment(channel.Id, unicodeFileName);

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, unicodeFileName, ChatToken(channel.Id, unicodeFileName));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.True(string.IsNullOrEmpty(fileResult.FileDownloadName));
        var disposition = controller.Response.Headers.ContentDisposition.ToString();
        Assert.Equal("inline; filename=\"r_sum_.pdf\"; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf", disposition);
    }

    [Fact]
    public async Task GetAttachment_DownloadQueryParamPresent_ForcesDownload()
    {
        var channel = new ChatChannel { Id = "chan-force-dl-query", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, "photo.jpg");

        var controller = CreateController(query: new Dictionary<string, StringValues> { ["download"] = "1" });
        var result = await controller.GetFile("chat", channel.Id, "photo.jpg", ChatToken(channel.Id, "photo.jpg"));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.Equal("photo.jpg", fileResult.FileDownloadName);
    }

    [Theory]
    [InlineData("page.html")]
    [InlineData("page.htm")]
    [InlineData("vector.svg")]
    [InlineData("data.xml")]
    [InlineData("document.xhtml")]
    public async Task GetAttachment_ForceDownloadExtensions_ForcesDownload(string fileName)
    {
        var channel = new ChatChannel { Id = "chan-xss-extensions", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, fileName);

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, fileName, ChatToken(channel.Id, fileName));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.Equal(fileName, fileResult.FileDownloadName);
    }

    [Theory]
    [InlineData("notes.txt", "text/plain")]
    [InlineData("table.csv", "text/csv")]
    [InlineData("doc.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("sheet.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("video.mp4", "video/mp4")]
    [InlineData("archive.zip", "application/x-zip-compressed")]
    public async Task GetAttachment_UnsafeInlineContentType_ForcesDownload(string fileName, string expectedContentType)
    {
        var channel = new ChatChannel { Id = "chan-unsafe-inline", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, fileName);

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, fileName, ChatToken(channel.Id, fileName));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.Equal(expectedContentType, fileResult.ContentType);
        Assert.Equal(fileName, fileResult.FileDownloadName);
    }

    // =========================================================================
    // GetAttachmentThumb Scenarios
    // =========================================================================

    [Theory]
    [InlineData("..", "image.png")]
    [InlineData("chan1", "..")]
    [InlineData("chan\0nel", "image.png")]
    [InlineData("chan1", "image\0.png")]
    [InlineData("", "image.png")]
    [InlineData("chan1", "")]
    public async Task GetAttachmentThumb_InvalidParameters_ReturnsBadRequest(string channelId, string fileName)
    {
        var result = await _controller.GetFileThumb("chat", channelId, fileName);
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var spokesResult = Assert.IsType<SpokesResult>(badRequest.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Invalid path parameters", spokesResult.ErrorMessage);
    }

    [Fact]
    public async Task GetAttachmentThumb_UserNotAuthorized_ReturnsForbid()
    {
        var channel = new ChatChannel
        {
            Id = "chan-thumb-forbid",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user2" }
        };
        _channelsRepo.Save(channel);

        var controller = CreateController();
        var result = await controller.GetFileThumb("chat", channel.Id, "image.png", ChatToken(channel.Id, "image.png", isThumbnail: true));
        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
        var payload = Assert.IsType<SpokesResult>(forbidden.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public async Task GetAttachmentThumb_ThumbFileExists_ReturnsThumbPhysicalFile()
    {
        var channel = new ChatChannel { Id = "chan-thumb-found", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, "photo.png_thumb.jpg", "thumb data");
        CreateChannelAttachment(channel.Id, "photo.png", "original data");

        var controller = CreateController();
        var result = await controller.GetFileThumb("chat", channel.Id, "photo.png", ChatToken(channel.Id, "photo.png", isThumbnail: true));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.EndsWith("photo.png_thumb.jpg", fileResult.FileName);
        Assert.Equal("image/jpeg", fileResult.ContentType);
        Assert.True(string.IsNullOrEmpty(fileResult.FileDownloadName));
        Assert.Contains("filename=\"photo.png_thumb.jpg\"", controller.Response.Headers.ContentDisposition.ToString());
    }

    [Fact]
    public async Task GetAttachmentThumb_ThumbDoesNotExistButOriginalExists_FallsBackToOriginal()
    {
        var channel = new ChatChannel { Id = "chan-thumb-fallback", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        CreateChannelAttachment(channel.Id, "photo.png", "original data");

        var controller = CreateController();
        var result = await controller.GetFileThumb("chat", channel.Id, "photo.png", ChatToken(channel.Id, "photo.png", isThumbnail: true));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.EndsWith("photo.png", fileResult.FileName);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.True(string.IsNullOrEmpty(fileResult.FileDownloadName));
        Assert.Contains("filename=\"photo.png\"", controller.Response.Headers.ContentDisposition.ToString());
    }

    [Fact]
    public async Task GetAttachmentThumb_NeitherThumbNorOriginalExists_ReturnsNotFound()
    {
        var channel = new ChatChannel { Id = "chan-thumb-none", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        var result = await _controller.GetFileThumb("chat", channel.Id, "missing.png", ChatToken(channel.Id, "missing.png", isThumbnail: true));
        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetAttachment_ModernPathFallback_ServesFile()
    {
        var channel = new ChatChannel
        {
            Id = "chan-modern-1",
            Name = "General",
            ChannelType = ChatChannelType.General,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        // Put file in modern Uploads/chat/chan-modern-1 instead of Attachments/chan-modern-1
        var dir = Path.Combine(_testDataPath, "Uploads", "chat", "chan-modern-1");
        Directory.CreateDirectory(dir);
        var fullPath = Path.Combine(dir, "modern-file.pdf");
        File.WriteAllText(fullPath, "modern-pdf-content");

        var result = await _controller.GetFile("chat", "chan-modern-1", "modern-file.pdf", ChatToken("chan-modern-1", "modern-file.pdf"));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(fullPath, fileResult.FileName);
    }

    [Fact]
    public async Task GetAttachment_EncryptedChannel_MissingKey_ReturnsBadRequest()
    {
        var channel = new ChatChannel
        {
            Id = "chan-enc-1",
            Name = "Encrypted",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        CreateChannelAttachment("chan-enc-1", "enc-file.pdf");

        var cryptoMock = new Mock<ICryptoService>();
        var controller = CreateController(crypto: cryptoMock.Object);

        var result = await controller.GetFile("chat", "chan-enc-1", "enc-file.pdf", ChatToken("chan-enc-1", "enc-file.pdf"));
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var spokesResult = Assert.IsType<SpokesResult>(badRequest.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Contains("encryption key", spokesResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetLegacyAttachment_ServesAttachmentViaLegacyRoute()
    {
        var channel = new ChatChannel
        {
            Id = "chan-legacy-route",
            Name = "General",
            ChannelType = ChatChannelType.General,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        var fullPath = CreateChannelAttachment("chan-legacy-route", "legacy-pic.jpg");

        var result = await _controller.GetLegacyAttachment("chan-legacy-route", "legacy-pic.jpg", ChatToken("chan-legacy-route", "legacy-pic.jpg"));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(fullPath, fileResult.FileName);
    }

    [Fact]
    public async Task GetLegacyAttachmentThumb_ServesThumbnailViaLegacyRoute()
    {
        var channel = new ChatChannel
        {
            Id = "chan-legacy-thumb",
            Name = "General",
            ChannelType = ChatChannelType.General,
            ParticipantIds = new List<string> { "user1" }
        };
        _channelsRepo.Save(channel);

        var thumbPath = CreateChannelAttachment("chan-legacy-thumb", "legacy-pic.jpg_thumb.jpg");

        var result = await _controller.GetLegacyAttachmentThumb("chan-legacy-thumb", "legacy-pic.jpg", ChatToken("chan-legacy-thumb", "legacy-pic.jpg", isThumbnail: true));
        var fileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(thumbPath, fileResult.FileName);
    }

    [Fact]
    public async Task GetFile_WithDisplayFileName_SetsContentDispositionToOriginalName()
    {
        var channel = new ChatChannel { Id = "chan-fn-display", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        const string storedName = "639303502351979221_6e15c5aa.pdf";
        CreateChannelAttachment(channel.Id, storedName, "%PDF-1.4");

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, storedName, t: ChatToken(channel.Id, storedName), fn: "sample-doc.pdf");
        Assert.IsType<PhysicalFileResult>(result);

        var disposition = controller.Response.Headers.ContentDisposition.ToString();
        Assert.Contains("filename=\"sample-doc.pdf\"", disposition);
        Assert.Contains("filename*=UTF-8''sample-doc.pdf", disposition);
        Assert.DoesNotContain(storedName, disposition);
    }

    [Fact]
    public async Task GetFile_WithDisplayFileNameAndDownloadQuery_SetsAttachmentFileDownloadName()
    {
        var channel = new ChatChannel { Id = "chan-fn-download", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        const string storedName = "639303502351979221_6e15c5aa.pdf";
        CreateChannelAttachment(channel.Id, storedName, "%PDF-1.4");

        var controller = CreateController();
        controller.HttpContext.Request.QueryString = new QueryString("?download=1");
        var result = await controller.GetFile("chat", channel.Id, storedName, t: ChatToken(channel.Id, storedName), fn: "sample-doc.pdf");
        var fileResult = Assert.IsType<PhysicalFileResult>(result);

        Assert.Equal("sample-doc.pdf", fileResult.FileDownloadName);
        var disposition = controller.Response.Headers.ContentDisposition.ToString();
        Assert.Contains("attachment; filename=\"sample-doc.pdf\"", disposition);
    }

    [Fact]
    public async Task GetFile_WithMismatchedDisplayExtension_FallsBackToStoredFileName()
    {
        var channel = new ChatChannel { Id = "chan-fn-mismatch", ChannelType = ChatChannelType.General };
        _channelsRepo.Save(channel);

        const string storedName = "639303502351979221_6e15c5aa.pdf";
        CreateChannelAttachment(channel.Id, storedName, "%PDF-1.4");

        var controller = CreateController();
        var result = await controller.GetFile("chat", channel.Id, storedName, t: ChatToken(channel.Id, storedName), fn: "evil.exe");
        Assert.IsType<PhysicalFileResult>(result);

        var disposition = controller.Response.Headers.ContentDisposition.ToString();
        Assert.Contains($"filename=\"{storedName}\"", disposition);
        Assert.DoesNotContain("evil.exe", disposition);
    }
}
