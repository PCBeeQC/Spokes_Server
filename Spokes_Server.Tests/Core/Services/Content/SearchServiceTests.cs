using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Content;

public class SearchServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;
    private readonly EmployeeRepository _employees;
    private readonly Mock<IUserPrivacyService> _mockPrivacy;
    private readonly Mock<UserService> _mockUserService;
    private readonly SearchService _service;

    public SearchServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_Search_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDataDir);

        Dictionary<string, string?> configDict = new()
        {
            { "DataPath", _testDataDir },
            { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        };
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        _employees = new EmployeeRepository(_persistence, _config);

        var mockAuthState = new Mock<AuthenticationStateProvider>();
        var openIdAccounts = new OpenIdAccountRepository(_persistence, _config);
        var hrCtx = new HrContext(_employees, null!, null!);
        var coreCtx = new CoreContext(null!, openIdAccounts, null!, null!, null!, null!);

        _mockUserService = new Mock<UserService>(
            mockAuthState.Object,
            hrCtx,
            coreCtx,
            (SessionService?)null,
            (Spokes_Server.Core.Services.Communication.Voice.VoiceChannelService?)null);
        _mockUserService.Setup(u => u.GetEmployeeAsync()).ReturnsAsync(new Employee
        {
            Id = "test-admin",
            FirstName = "Test",
            LastName = "Admin",
            IsActive = true,
            IsAdmin = true
        });

        _mockPrivacy = new Mock<IUserPrivacyService>();
        _mockPrivacy.Setup(p => p.CanViewDirectory(It.IsAny<Employee?>())).Returns(true);
        _mockPrivacy.Setup(p => p.FilterDiscoverableEmployees(It.IsAny<Employee?>(), It.IsAny<IEnumerable<Employee>>()))
            .Returns<Employee?, IEnumerable<Employee>>((_, emps) => emps.ToList());
        _mockPrivacy.Setup(p => p.CanViewUserEmail(It.IsAny<Employee?>(), It.IsAny<Employee?>()))
            .Returns<Employee?, Employee?>((caller, target) =>
                caller != null && target != null &&
                (caller.IsEffectiveAdmin || caller.Id == target.Id || target.IsEmailPublic));

        var db = new Database(hrCtx, null!, coreCtx);
        _service = new SearchService(db, _mockPrivacy.Object, _mockUserService.Object);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
    }

    [Fact]
    public void Search_ReturnsEmpty_ForShortOrEmptyQuery()
    {
        Assert.Empty(_service.Search(""));
        Assert.Empty(_service.Search("a"));
        Assert.Empty(_service.Search("  "));
    }

    [Fact]
    public void Search_FindsMatchingEmployees_RespectingPrivacy()
    {
        _employees.Save(new Employee
        {
            Id = "emp-1",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@acme.test",
            IsActive = true,
            IsEmailPublic = true
        });
        _employees.Save(new Employee
        {
            Id = "emp-2",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test",
            IsActive = true,
            IsEmailPublic = false
        });

        var results = _service.Search("Tremblay");
        var hit = Assert.Single(results);
        Assert.Equal("Alex Tremblay", hit.Title);
        Assert.Equal(SearchResultCategory.Employee, hit.Category);
    }

    [Fact]
    public void Search_AggregatesActiveModuleSearchProviders()
    {
        var mockProvider = new Mock<ISearchProvider>();
        mockProvider.SetupGet(p => p.ModuleId).Returns("TestMod");
        mockProvider.Setup(p => p.Search("widget", It.IsAny<Employee>())).Returns(
        [
            new SearchResult { Title = "Widget Project", Category = SearchResultCategory.Project, Url = "/projects/1" }
        ]);

        var mockRegistry = new Mock<ISpokesModuleRegistry>();
        mockRegistry.Setup(r => r.IsModuleActive("TestMod", It.IsAny<IServiceProvider>())).Returns(true);

        var hrCtx = new HrContext(_employees, null!, null!);
        var coreCtx = new CoreContext(null!, new OpenIdAccountRepository(_persistence, _config), null!, null!, null!, null!);
        var db = new Database(hrCtx, null!, coreCtx);
        var service = new SearchService(db, _mockPrivacy.Object, _mockUserService.Object, [mockProvider.Object], null, mockRegistry.Object, new Mock<IServiceProvider>().Object);

        var results = service.Search("widget");
        Assert.Contains(results, r => r.Title == "Widget Project" && r.Category == SearchResultCategory.Project);
    }
}
