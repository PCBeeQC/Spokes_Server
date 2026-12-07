using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Integration;

public class StandaloneFamilyEditionTests : IClassFixture<SpokesTestWebApplicationFactory>
{
    private readonly SpokesTestWebApplicationFactory _factory;

    public StandaloneFamilyEditionTests(SpokesTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void StandaloneFamilyHost_RegistersZeroOptionalModules_AndExposesOnlyFamilyEdition()
    {
        var registry = _factory.Services.GetRequiredService<ISpokesModuleRegistry>();
        Assert.Empty(registry.Modules);
        Assert.Single(registry.InstalledEditions);
        Assert.Equal("Family", registry.InstalledEditions[0]);
        Assert.Equal(["Family"], registry.FilterAvailableEditions(["Family", "Business"]));
        Assert.False(registry.IsModuleActive("Business", _factory.Services));
    }

    [Fact]
    public void StandaloneFamilyHost_PermissionCatalogContainsOnlyFamilyCategories()
    {
        var catalog = _factory.Services.GetRequiredService<IPermissionCatalogService>();
        var categories = catalog.GetAllCategories();

        Assert.Contains("Admin", categories.Keys);
        Assert.Contains("Chat", categories.Keys);
        Assert.Contains("Calendar", categories.Keys);
        Assert.Contains("Albums", categories.Keys);
        Assert.Contains("Meetings", categories.Keys);
        Assert.DoesNotContain("External Sharing", categories.Keys);

        Assert.DoesNotContain("Projects", categories.Keys);
        Assert.DoesNotContain("Finance", categories.Keys);
        Assert.DoesNotContain("Purchases", categories.Keys);
        Assert.DoesNotContain("Timesheets", categories.Keys);
        Assert.DoesNotContain("Email", categories.Keys);
    }

    [Fact]
    public void StandaloneFamilyHost_AppLabelsReturnsFamilyTerminology()
    {
        using var scope = _factory.Services.CreateScope();
        var labels = scope.ServiceProvider.GetRequiredService<AppLabelService>();

        Assert.Equal("Group", labels.Team);
        Assert.Equal("Member", labels.Employee);
        Assert.Equal("Server", labels.Company);
    }

    [Theory]
    [InlineData("/projects")]
    [InlineData("/accounting")]
    [InlineData("/timesheet")]
    [InlineData("/email")]
    [InlineData("/business/settings")]
    public async Task StandaloneFamilyHost_BusinessRoutesReturnNotFound(string businessRoute)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync(businessRoute);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
