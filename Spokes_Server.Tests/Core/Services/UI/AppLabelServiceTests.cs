using Microsoft.Extensions.DependencyInjection;
using Moq;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Tests.Core.Services.UI;

public class AppLabelServiceTests
{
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

        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var service = new AppLabelService(
            null,
            [mockProvider.Object],
            mockRegistry.Object,
            serviceProvider);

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
