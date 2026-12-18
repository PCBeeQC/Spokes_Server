using Spokes_Server.Core.Services.Communication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using System.IO;
using System.Security.Claims;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Tests.Controllers;

public class MediaControllerTests : TestDataTestBase
{
    private readonly string _webRootPath;
    private readonly Mock<IConfiguration> _mockConfig;
    private readonly CompanyProfileRepository _companyRepo;
    private readonly EmployeeRepository _employeeRepo;
    private readonly OpenIdAccountRepository _openIdAccountRepo;
    private readonly BotIntegrationRepository _botRepo;
    private readonly ChannelWebhookRepository _webhookRepo;
    private readonly Mock<IWebHostEnvironment> _mockEnv;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly AvatarGeneratorService _avatarGenerator;
    private readonly UserService _userService;
    private readonly MediaController _controller;

    public MediaControllerTests()
    {
        _webRootPath = Path.Combine(Path.GetTempPath(), "Spokes_Test_WebRoot_" + Guid.NewGuid().ToString());
        Directory.CreateDirectory(_webRootPath);

        _mockConfig = new Mock<IConfiguration>();
        _mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        _mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var mockLogger = new Mock<ILogger<DiskPersistenceService>>();
        var writer = new DiskPersistenceService(mockLogger.Object);

        _companyRepo = new CompanyProfileRepository(writer, _mockConfig.Object);

        _mockEnv = new Mock<IWebHostEnvironment>();
        _mockEnv.Setup(e => e.WebRootPath).Returns(_webRootPath);

        var services = new ServiceCollection();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var serviceProvider = services.BuildServiceProvider();
        _dataProtection = serviceProvider.GetRequiredService<IDataProtectionProvider>();

        _employeeRepo = new EmployeeRepository(writer, _mockConfig.Object);
        _openIdAccountRepo = new OpenIdAccountRepository(writer, _mockConfig.Object);
        _botRepo = new BotIntegrationRepository(writer, _mockConfig.Object);
        _webhookRepo = new ChannelWebhookRepository(writer, _mockConfig.Object);

        _employeeRepo.Save(new Employee { Id = "TestUser", IsActive = true, FirstName = "Test", LastName = "User" });
        _openIdAccountRepo.Save(new OpenIdAccount { Sub = "TestUser", LinkedEmployeeId = "TestUser" });

        var mockPrincipal = CreateClaimsPrincipal("TestUser");

        var mockAuthStateProvider = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        mockAuthStateProvider
            .Setup(a => a.GetAuthenticationStateAsync())
            .ReturnsAsync(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(mockPrincipal));

        _userService = new UserService(mockAuthStateProvider.Object, new Spokes_Server.Aggregate.Contexts.HrContext(_employeeRepo, null!, null!), new Spokes_Server.Aggregate.Contexts.CoreContext(null!, _openIdAccountRepo, null!, null!, null!, null!));
        _avatarGenerator = new AvatarGeneratorService(_mockEnv.Object);

        _controller = CreateController(mockPrincipal);
    }

    private static ClaimsPrincipal CreateClaimsPrincipal(string employeeId)
    {
        var identity = new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.NameIdentifier, employeeId),
            new Claim("sub", employeeId),
            new Claim("EmployeeId", employeeId)
        }, "mock");
        return new ClaimsPrincipal(identity);
    }

    private MediaController CreateController(
        ClaimsPrincipal? user = null,
        IEnumerable<IFileAccessProvider>? providers = null,
        IDataProtectionProvider? dataProtection = null,
        IMemoryCache? memoryCache = null)
    {
        var provs = providers ?? new List<IFileAccessProvider> { new AvatarFileAccessProvider() };
        var dp = dataProtection ?? _dataProtection;
        var fileService = new Spokes_Server.Core.Services.Storage.FileService(_mockConfig.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<Spokes_Server.Core.Services.Storage.FileService>.Instance, new Spokes_Server.Core.Services.Security.CryptoService());
        var fileAuth = new Spokes_Server.Core.Services.Storage.FileAuthorizationService(provs, [], _companyRepo);

        var controller = new MediaController(
            _companyRepo,
            _employeeRepo,
            _mockEnv.Object,
            dp,
            _avatarGenerator,
            _userService,
            fileService,
            fileAuth,
            memoryCache: memoryCache,
            botRepo: _botRepo,
            webhookRepo: _webhookRepo);

        var httpContext = new DefaultHttpContext();
        if (user != null)
        {
            httpContext.User = user;
        }
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return controller;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (Directory.Exists(_webRootPath))
        {
            try 
            { 
                Directory.Delete(_webRootPath, true); 
            } 
            catch (Exception ex) 
            { 
                System.Diagnostics.Debug.WriteLine($"Failed to delete test directory: {ex.Message}"); 
            }
        }
    }

    [Fact]
    public void GetIcon_ReturnsFallbackFavicon_WhenNoIconAndNoDefaultAndNoFavicon()
    {
        // Even if favicon doesn't exist, PhysicalFile result is returned. ASP.NET core serves PhysicalFile based on path.
        var result = _controller.GetIcon();
        var physicalFileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Contains("favicon.ico", physicalFileResult.FileName);
        Assert.Equal("image/x-icon", physicalFileResult.ContentType);
    }

    [Fact]
    public void GetIcon_ReturnsDefaultIcon_WhenExists()
    {
        File.WriteAllText(Path.Combine(_webRootPath, "default-icon-192.png"), "dummy content");

        var result = _controller.GetIcon();
        var physicalFileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Contains("default-icon-192.png", physicalFileResult.FileName);
        Assert.Equal("image/png", physicalFileResult.ContentType);
    }

    [Fact]
    public void GetIcon_ReturnsBase64Image_WhenConfigured()
    {
        var base64 = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        var profile = new CompanyProfile { IconBase64 = "data:image/png;base64," + base64 };
        _companyRepo.Save(profile);

        var result = _controller.GetIcon();
        var fileContentResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileContentResult.ContentType);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, fileContentResult.FileContents);
    }

    [Fact]
    public void GetIcon_ReturnsFallback_WhenBase64IsInvalid()
    {
        var profile = new CompanyProfile { IconBase64 = "data:image/png;base64,invalid-base64!" };
        _companyRepo.Save(profile);

        var result = _controller.GetIcon();
        var physicalFileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Contains("favicon.ico", physicalFileResult.FileName);
    }

    [Fact]
    public void GetLogo_ReturnsLogoBase64_WhenConfigured()
    {
        var logoBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x01, 0x02 };
        var base64 = Convert.ToBase64String(logoBytes);
        var profile = new CompanyProfile { LogoBase64 = "data:image/png;base64," + base64 };
        _companyRepo.Save(profile);

        var result = _controller.GetLogo();
        var fileContentResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileContentResult.ContentType);
        Assert.Equal(logoBytes, fileContentResult.FileContents);
    }

    [Fact]
    public void GetLogo_FallsBackToIcon_WhenLogoNotConfigured()
    {
        var iconBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x09, 0x09 };
        var base64 = Convert.ToBase64String(iconBytes);
        var profile = new CompanyProfile 
        { 
            LogoBase64 = string.Empty,
            IconBase64 = "data:image/png;base64," + base64 
        };
        _companyRepo.Save(profile);

        var result = _controller.GetLogo();
        var fileContentResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileContentResult.ContentType);
        Assert.Equal(iconBytes, fileContentResult.FileContents);
    }

    [Fact]
    public void MediaController_IconAndLogo_AllowAnonymous()
    {
        var classAuthorize = typeof(MediaController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true);
        Assert.Empty(classAuthorize);

        var classAllowAnon = typeof(MediaController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true);
        Assert.NotEmpty(classAllowAnon);

        var getIconMethod = typeof(MediaController).GetMethod(nameof(MediaController.GetIcon));
        var getLogoMethod = typeof(MediaController).GetMethod(nameof(MediaController.GetLogo));

        Assert.NotNull(getIconMethod);
        Assert.NotNull(getLogoMethod);

        var iconAllowAnon = getIconMethod.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true);
        var logoAllowAnon = getLogoMethod.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true);

        Assert.NotEmpty(iconAllowAnon);
        Assert.NotEmpty(logoAllowAnon);
    }

    private static byte[] CreateSyntheticPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.SteelBlue);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 3f, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    [Fact]
    public void GetLogo_WithHeightParam_ResizesToWebpPreservingAspectRatio()
    {
        var pngBytes = CreateSyntheticPng(512, 256);
        _companyRepo.Save(new CompanyProfile
        {
            LogoBase64 = "data:image/png;base64," + Convert.ToBase64String(pngBytes),
            LogoVersion = 2
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = CreateController(memoryCache: cache);

        var result = controller.GetLogo(h: 96);
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/webp", fileResult.ContentType);

        using var decoded = SKBitmap.Decode(fileResult.FileContents);
        Assert.NotNull(decoded);
        Assert.Equal(192, decoded.Width);
        Assert.Equal(96, decoded.Height);
    }

    [Fact]
    public void GetIcon_WithHeightParam_ResizesAndCachesInMemoryCache()
    {
        var pngBytes = CreateSyntheticPng(256, 256);
        _companyRepo.Save(new CompanyProfile
        {
            IconBase64 = "data:image/png;base64," + Convert.ToBase64String(pngBytes),
            IconVersion = 3
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = CreateController(memoryCache: cache);

        var first = Assert.IsType<FileContentResult>(controller.GetIcon(h: 96));
        var second = Assert.IsType<FileContentResult>(controller.GetIcon(h: 96));

        Assert.Equal("image/webp", first.ContentType);
        Assert.Same(first.FileContents, second.FileContents);

        using var decoded = SKBitmap.Decode(first.FileContents);
        Assert.NotNull(decoded);
        Assert.Equal(96, decoded.Width);
        Assert.Equal(96, decoded.Height);
    }

    [Fact]
    public void GetLogo_WithHeightParam_SkipsResizeForGif()
    {
        var gifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00 };
        _companyRepo.Save(new CompanyProfile
        {
            LogoBase64 = "data:image/gif;base64," + Convert.ToBase64String(gifBytes),
            LogoVersion = 1
        });

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = CreateController(memoryCache: cache);

        var result = Assert.IsType<FileContentResult>(controller.GetLogo(h: 96));
        Assert.Equal("image/gif", result.ContentType);
        Assert.Equal(gifBytes, result.FileContents);
    }

    [Fact]
    public void GetLogo_WithoutHeightParam_ReturnsOriginalPngBytes()
    {
        var pngBytes = CreateSyntheticPng(512, 256);
        _companyRepo.Save(new CompanyProfile
        {
            LogoBase64 = "data:image/png;base64," + Convert.ToBase64String(pngBytes),
            LogoVersion = 1
        });

        var result = Assert.IsType<FileContentResult>(_controller.GetLogo());
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal(pngBytes, result.FileContents);
    }

    // ==========================================
    // GetAvatar Tests
    // ==========================================

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void GetAvatar_UnauthenticatedWithoutToken_ReturnsUnauthorized(string? token)
    {
        // Arrange
        var unauthenticatedUser = new ClaimsPrincipal(new ClaimsIdentity());
        var controller = CreateController(user: unauthenticatedUser);

        // Act
        var result = controller.GetAvatar("TestUser", t: token);

        // Assert
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Theory]
    [InlineData(false, false, false)] // Missing employee in repo
    [InlineData(true, false, false)]  // Inactive user
    [InlineData(true, true, true)]    // Banned user
    public void GetAvatar_InvalidOrRestrictedAccountWithoutToken_ReturnsUnauthorized(bool seedEmployee, bool isActive, bool isBanned)
    {
        var empId = $"RestrictedUser_{Guid.NewGuid():N}";
        if (seedEmployee)
        {
            _employeeRepo.Save(new Employee { Id = empId, IsActive = isActive, IsBanned = isBanned, FirstName = "Restricted", LastName = "User" });
            _openIdAccountRepo.Save(new OpenIdAccount { Sub = empId, LinkedEmployeeId = empId });
        }

        var controller = CreateController(user: CreateClaimsPrincipal(empId));

        var result = controller.GetAvatar("TestUser", t: null);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public void GetAvatar_SuspendedUserWithoutToken_AllowsReadOnlyAccess()
    {
        // Arrange
        var empId = "SuspendedUser_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee { Id = empId, IsActive = true, IsSuspended = true, FirstName = "Suspended", LastName = "User" });
        _openIdAccountRepo.Save(new OpenIdAccount { Sub = empId, LinkedEmployeeId = empId });

        var user = CreateClaimsPrincipal(empId);
        var controller = CreateController(user: user);

        // Act
        var result = controller.GetAvatar("TestUser", t: null);

        // Assert
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.NotEmpty(fileResult.FileContents);
    }

    [Fact]
    public void GetAvatar_UnauthenticatedWithValidPushToken_AllowsAccess()
    {
        // Arrange
        var targetEmpId = "TargetUser_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee { Id = targetEmpId, FirstName = "Jane", LastName = "Doe", IsActive = true });

        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var expiry = DateTime.UtcNow.AddMinutes(30).Ticks;
        var token = protector.Protect($"{targetEmpId}|{expiry}");

        var unauthenticatedUser = new ClaimsPrincipal(new ClaimsIdentity());
        var controller = CreateController(user: unauthenticatedUser);

        // Act
        var result = controller.GetAvatar(targetEmpId, t: token);

        // Assert
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.NotEmpty(fileResult.FileContents);
    }

    [Fact]
    public void GetAvatar_ExpiredPushToken_ReturnsUnauthorized()
    {
        // Arrange
        var targetEmpId = "TargetUser_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee { Id = targetEmpId, FirstName = "Jane", LastName = "Doe", IsActive = true });

        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var expiry = DateTime.UtcNow.AddMinutes(-10).Ticks;
        var token = protector.Protect($"{targetEmpId}|{expiry}");

        var unauthenticatedUser = new ClaimsPrincipal(new ClaimsIdentity());
        var controller = CreateController(user: unauthenticatedUser);

        // Act
        var result = controller.GetAvatar(targetEmpId, t: token);

        // Assert
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Fact]
    public void GetAvatar_PushTokenForDifferentUser_ReturnsUnauthorized()
    {
        // Arrange
        var targetEmpId = "TargetUser_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee { Id = targetEmpId, FirstName = "Jane", LastName = "Doe", IsActive = true });

        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var expiry = DateTime.UtcNow.AddMinutes(30).Ticks;
        var token = protector.Protect($"DifferentUser|{expiry}");

        var unauthenticatedUser = new ClaimsPrincipal(new ClaimsIdentity());
        var controller = CreateController(user: unauthenticatedUser);

        // Act
        var result = controller.GetAvatar(targetEmpId, t: token);

        // Assert
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Theory]
    [InlineData("not-a-valid-encrypted-token")]
    [InlineData("gibberish==")]
    public void GetAvatar_MalformedPushToken_ReturnsUnauthorized(string invalidToken)
    {
        // Arrange
        var controller = CreateController(user: new ClaimsPrincipal(new ClaimsIdentity()));

        // Act
        var result = controller.GetAvatar("TestUser", t: invalidToken);

        // Assert
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(payload.IsSuccess);
    }

    [Theory]
    [InlineData("TestUser")] // Missing delimiter and ticks
    [InlineData("TestUser|")] // Missing ticks
    [InlineData("TestUser|NotNumericTicks")] // Non-numeric ticks
    [InlineData("TestUser|12345|ExtraPart")] // Too many parts
    public void GetAvatar_PushTokenInvalidPayloadFormat_ReturnsUnauthorized(string payload)
    {
        // Arrange
        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var token = protector.Protect(payload);

        var controller = CreateController(user: new ClaimsPrincipal(new ClaimsIdentity()));

        // Act
        var result = controller.GetAvatar("TestUser", t: token);

        // Assert
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        var spokesResult = Assert.IsType<SpokesResult>(unauthorized.Value);
        Assert.False(spokesResult.IsSuccess);
    }

    [Fact]
    public void GetAvatar_EmployeeNotFound_ReturnsCompanyIconFallback()
    {
        // Arrange & Act
        var result = _controller.GetAvatar("NonExistentUserId", t: null);

        // Assert
        var physicalFileResult = Assert.IsType<PhysicalFileResult>(result);
        Assert.Contains("favicon.ico", physicalFileResult.FileName);
        Assert.Equal("image/x-icon", physicalFileResult.ContentType);
    }

    [Fact]
    public void GetAvatar_EmployeeNotFound_WithConfiguredCompanyIcon_ReturnsCompanyIcon()
    {
        // Arrange
        var iconBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0xFE, 0xED };
        _companyRepo.Save(new CompanyProfile
        {
            IconBase64 = "data:image/png;base64," + Convert.ToBase64String(iconBytes)
        });

        // Act
        var result = _controller.GetAvatar("NonExistentUserId", t: null);

        // Assert
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.Equal(iconBytes, fileResult.FileContents);
    }

    [Fact]
    public void GetAvatar_FileAccessProviderDeniesAccess_ReturnsForbid()
    {
        // Arrange
        var targetEmpId = "TargetUser_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee { Id = targetEmpId, FirstName = "Target", LastName = "User", IsActive = true });

        var mockProvider = new Mock<IFileAccessProvider>();
        mockProvider.Setup(p => p.Category).Returns("avatars");
        mockProvider.Setup(p => p.CanAccess(It.IsAny<Employee>(), targetEmpId)).Returns(false);

        var controller = CreateController(
            user: CreateClaimsPrincipal("TestUser"),
            providers: new[] { mockProvider.Object });

        // Act
        var result = controller.GetAvatar(targetEmpId, t: null);

        // Assert
        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
        var payload = Assert.IsType<SpokesResult>(forbidden.Value);
        Assert.False(payload.IsSuccess);
        mockProvider.Verify(p => p.CanAccess(It.Is<Employee>(e => e.Id == "TestUser"), targetEmpId), Times.Once);
    }

    [Theory]
    [InlineData("../avatar.png")]
    [InlineData("folder/avatar.png")]
    [InlineData("folder\\avatar.png")]
    [InlineData("..\\avatar.png")]
    [InlineData("avatar..png")]
    [InlineData("/avatar.png")]
    [InlineData("\\avatar.png")]
    public void GetAvatar_InvalidAvatarFileName_ReturnsBadRequest(string invalidFileName)
    {
        // Arrange
        var empId = "InvalidAvatarEmp_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "Bad",
            LastName = "Avatar",
            AvatarFile = invalidFileName,
            IsActive = true
        });

        // Act
        var result = _controller.GetAvatar(empId, t: null);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var payload = Assert.IsType<SpokesResult>(badRequest.Value);
        Assert.False(payload.IsSuccess);
        Assert.Equal("Invalid avatar file name.", payload.Error);
    }

    [Fact]
    public void GetAvatar_ValidAvatarFileExistsOnDisk_ReturnsPhysicalFileResult()
    {
        // Arrange
        var empId = "DiskAvatarEmp_" + Guid.NewGuid().ToString("N");
        var employeeDir = Path.Combine(_testDataPath, "Employees", empId);
        Directory.CreateDirectory(employeeDir);
        var avatarPath = Path.Combine(employeeDir, "my_avatar.png");
        File.WriteAllBytes(avatarPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x05, 0x06 });

        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "Disk",
            LastName = "User",
            AvatarFile = "my_avatar.png",
            IsActive = true
        });

        // Act
        var result = _controller.GetAvatar(empId, t: null);

        // Assert
        var physicalFile = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal("image/png", physicalFile.ContentType);
        Assert.Equal(Path.GetFullPath(avatarPath), physicalFile.FileName);
    }

    [Fact]
    public void GetAvatar_NoAvatarFile_GeneratesDynamicAvatar()
    {
        // Arrange
        var empId = "DynamicEmp_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "Alice",
            LastName = "Smith",
            ProfileColor = "#4CAF50",
            AvatarFile = null,
            IsActive = true
        });

        // Act
        var result = _controller.GetAvatar(empId, t: null);

        // Assert
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.NotEmpty(fileResult.FileContents);
    }

    [Fact]
    public void GetAvatar_AvatarFileDoesNotExistOnDisk_FallsBackToDynamicAvatar()
    {
        // Arrange
        var empId = "MissingDiskEmp_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "Bob",
            LastName = "Builder",
            ProfileColor = "#FF9800",
            AvatarFile = "nonexistent_avatar.png",
            IsActive = true
        });

        // Act
        var result = _controller.GetAvatar(empId, t: null);

        // Assert
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.NotEmpty(fileResult.FileContents);
    }

    [Fact]
    public void GetAvatar_UnauthenticatedWithValidToken_ServesExistingAvatarFile()
    {
        // Arrange
        var empId = "TokenDiskEmp_" + Guid.NewGuid().ToString("N");
        var employeeDir = Path.Combine(_testDataPath, "Employees", empId);
        Directory.CreateDirectory(employeeDir);
        var avatarPath = Path.Combine(employeeDir, "token_avatar.png");
        File.WriteAllBytes(avatarPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x11, 0x22 });

        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "Token",
            LastName = "Target",
            AvatarFile = "token_avatar.png",
            IsActive = true
        });

        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var token = protector.Protect($"{empId}|{DateTime.UtcNow.AddMinutes(15).Ticks}");

        var unauthenticatedUser = new ClaimsPrincipal(new ClaimsIdentity());
        var controller = CreateController(user: unauthenticatedUser);

        // Act
        var result = controller.GetAvatar(empId, t: token);

        // Assert
        var physicalFile = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal("image/png", physicalFile.ContentType);
        Assert.Equal(Path.GetFullPath(avatarPath), physicalFile.FileName);
    }

    [Fact]
    public void GetAvatar_NoAvatarProviderRegistered_ReturnsForbidden()
    {
        // Arrange
        var empId = "NoProviderEmp_" + Guid.NewGuid().ToString("N");
        _employeeRepo.Save(new Employee
        {
            Id = empId,
            FirstName = "No",
            LastName = "Provider",
            IsActive = true
        });

        var controller = CreateController(
            user: CreateClaimsPrincipal("TestUser"),
            providers: Enumerable.Empty<IFileAccessProvider>());

        // Act
        var result = controller.GetAvatar(empId, t: null);

        // Assert - fail closed when no avatar provider is registered
        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
    }

    [Fact]
    public void GetAvatar_HasAllowAnonymousAttribute()
    {
        var method = typeof(MediaController).GetMethod(nameof(MediaController.GetAvatar));
        Assert.NotNull(method);
        var attr = method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), inherit: true);
        Assert.NotEmpty(attr);
    }

    [Fact]
    public void GetAvatar_BotWithUploadedAvatar_ServesPhysicalFileWithPushToken()
    {
        var bot = new BotIntegration
        {
            Id = "bot-upload-1",
            DisplayName = "Helper Bot",
            Handle = "helper",
            ProfileColor = "#1E88E5",
            AvatarFile = "avatar.png",
            AvatarVersion = 1
        };
        _botRepo.Save(bot);

        var senderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        var avatarDir = Path.Combine(_testDataPath, "Integrations", "Avatars", senderId);
        Directory.CreateDirectory(avatarDir);
        var avatarPath = Path.Combine(avatarDir, "avatar.png");
        File.WriteAllBytes(avatarPath, CreateSyntheticPng(64, 64));

        var protector = _dataProtection.CreateProtector("AvatarPushToken");
        var token = protector.Protect($"{senderId}|{DateTime.UtcNow.AddMinutes(15).Ticks}");

        var controller = CreateController(user: new ClaimsPrincipal(new ClaimsIdentity()));
        var result = controller.GetAvatar(senderId, t: token);

        var physical = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal("image/png", physical.ContentType);
        Assert.Equal(Path.GetFullPath(avatarPath), physical.FileName);
    }

    [Fact]
    public void GetAvatar_BotOrWebhookWithoutUploadedAvatar_GeneratesUniformDefaultAvatarInsteadOfServerIcon()
    {
        var serverIconBytes = CreateSyntheticPng(64, 64);
        _companyRepo.Save(new CompanyProfile
        {
            IconBase64 = "data:image/png;base64," + Convert.ToBase64String(serverIconBytes)
        });

        var webhook = new ChannelWebhook
        {
            Id = "wh-default-1",
            ChannelId = "ch-1",
            Name = "Grafana Alerts",
            ProfileColor = "#E53935"
        };
        _webhookRepo.Save(webhook);

        var senderId = IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id);
        var result = _controller.GetAvatar(senderId, t: null);

        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/png", fileResult.ContentType);
        Assert.NotEqual(serverIconBytes, fileResult.FileContents);

        using var bitmap = SKBitmap.Decode(fileResult.FileContents);
        Assert.NotNull(bitmap);
        var sample = bitmap.GetPixel(96, 20);
        Assert.Equal(0xE5, sample.Red);
        Assert.Equal(0x39, sample.Green);
        Assert.Equal(0x35, sample.Blue);
    }
}

