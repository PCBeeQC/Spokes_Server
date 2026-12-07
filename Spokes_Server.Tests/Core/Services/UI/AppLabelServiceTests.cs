using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Tests.Core.Services.UI;

public class AppLabelServiceTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly AppLabelService _service;

    public AppLabelServiceTests()
    {
        var services = new ServiceCollection();

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        services.AddSingleton<IConfiguration>(mockConfig.Object);

        services.AddLogging(builder => builder.AddConsole());
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();
        _service = new AppLabelService(_db.CoreContext);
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

    [Theory]
    [InlineData("Family")]
    [InlineData("Business")]
    [InlineData("Community")]
    [InlineData(null)]
    [InlineData("")]
    public void AppLabels_StandaloneFamilyWithoutModuleProvider_ReturnsFamilyLabels(string? edition)
    {
        SetEdition(edition);

        Assert.Equal("Group", _service.Team);
        Assert.Equal("Groups", _service.Teams);
        Assert.Equal("Member", _service.Employee);
        Assert.Equal("Members", _service.Employees);
        Assert.Equal("Menu", _service.Favorites);
        Assert.Equal("Server", _service.Company);
        Assert.Equal("Email", _service.Email);
    }

    [Fact]
    public void AppLabels_WhenActiveEditionLabelProviderRegistered_UsesProviderLabelsAndReactsToToggle()
    {
        bool isActive = true;
        var mockProvider = new Mock<IEditionLabelProvider>();
        mockProvider.SetupGet(p => p.ModuleId).Returns("Business");
        mockProvider.SetupGet(p => p.Team).Returns("Team");
        mockProvider.SetupGet(p => p.Teams).Returns("Teams");
        mockProvider.SetupGet(p => p.Employee).Returns("Employee");
        mockProvider.SetupGet(p => p.Employees).Returns("Employees");
        mockProvider.SetupGet(p => p.Favorites).Returns("Favorites");
        mockProvider.SetupGet(p => p.Company).Returns("Company");
        mockProvider.SetupGet(p => p.Email).Returns("Business Email");

        var mockRegistry = new Mock<ISpokesModuleRegistry>();
        mockRegistry.Setup(r => r.IsModuleActive("Business", It.IsAny<IServiceProvider>())).Returns(() => isActive);

        var service = new AppLabelService(
            _db.CoreContext,
            null,
            [mockProvider.Object],
            mockRegistry.Object,
            _serviceProvider);

        Assert.Equal("Team", service.Team);
        Assert.Equal("Teams", service.Teams);
        Assert.Equal("Employee", service.Employee);
        Assert.Equal("Employees", service.Employees);
        Assert.Equal("Favorites", service.Favorites);
        Assert.Equal("Company", service.Company);
        Assert.Equal("Business Email", service.Email);

        isActive = false;
        Assert.Equal("Group", service.Team);
        Assert.Equal("Member", service.Employee);
        Assert.Equal("Server", service.Company);
    }
}
