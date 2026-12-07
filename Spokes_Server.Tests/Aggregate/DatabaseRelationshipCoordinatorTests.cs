using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Xunit;

namespace Spokes_Server.Tests.Aggregate;

public class DatabaseRelationshipCoordinatorTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly DatabaseRelationshipCoordinator _coordinator;

    public DatabaseRelationshipCoordinatorTests()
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
        _coordinator = _serviceProvider.GetRequiredService<DatabaseRelationshipCoordinator>();
        _coordinator.RegisterSubscriptions();
    }

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    [Fact]
    public void CompanyProfile_OnSaved_UpdatesPermissionGroupReferences_OnAllMatchingEmployees()
    {
        var profile = _db.CompanyProfile.Get();
        var pg1 = new PermissionGroup { Id = "pg-coord-1", Name = "Original Name" };
        profile.PermissionGroups = new List<PermissionGroup> { pg1 };
        _db.CompanyProfile.Save(profile);

        var emp = new Employee
        {
            Id = "emp-coord-1",
            FirstName = "Dave",
            PermissionGroupId = "pg-coord-1"
        };
        _db.Employees.Save(emp);

        pg1.Name = "Updated Group Name";
        _db.CompanyProfile.Save(profile);

        var updatedEmp = _db.Employees.GetById("emp-coord-1");
        Assert.NotNull(updatedEmp);
        Assert.Single(updatedEmp.PermissionGroups);
        Assert.Equal("Updated Group Name", updatedEmp.PermissionGroups[0].Name);
    }

    [Fact]
    public void Employees_OnSaved_WhenPermissionGroupIdMatchesProfile_LinksPermissionGroup()
    {
        var profile = _db.CompanyProfile.Get();
        var pg = new PermissionGroup { Id = "pg-coord-role", Name = "Engineering" };
        profile.PermissionGroups = new List<PermissionGroup> { pg };
        _db.CompanyProfile.Save(profile);

        var emp = new Employee
        {
            Id = "emp-coord-2",
            FirstName = "Eve",
            PermissionGroupId = "pg-coord-role"
        };
        _db.Employees.Save(emp);

        var fetchedEmp = _db.Employees.GetById("emp-coord-2");
        Assert.NotNull(fetchedEmp);
        Assert.Single(fetchedEmp.PermissionGroups);
        Assert.Equal("Engineering", fetchedEmp.PermissionGroups[0].Name);
    }

    [Fact]
    public void Employees_OnSaved_WhenPermissionGroupIdCleared_SetsPermissionGroupToNull()
    {
        var profile = _db.CompanyProfile.Get();
        var pg = new PermissionGroup { Id = "pg-coord-role2", Name = "Sales" };
        profile.PermissionGroups = new List<PermissionGroup> { pg };
        _db.CompanyProfile.Save(profile);

        var emp = new Employee
        {
            Id = "emp-coord-3",
            FirstName = "Frank",
            PermissionGroupId = "pg-coord-role2"
        };
        _db.Employees.Save(emp);
        Assert.Single(_db.Employees.GetById("emp-coord-3")!.PermissionGroups);

        emp.PermissionGroupId = null;
        _db.Employees.Save(emp);

        var clearedEmp = _db.Employees.GetById("emp-coord-3");
        Assert.NotNull(clearedEmp);
        Assert.Empty(clearedEmp.PermissionGroups);
    }

    [Fact]
    public async Task StartAsync_And_IdempotentRegisterSubscriptions_WorksCorrectly()
    {
        _coordinator.RegisterSubscriptions();
        _coordinator.RegisterSubscriptions();

        await _coordinator.StartAsync(CancellationToken.None);
        await _coordinator.StopAsync(CancellationToken.None);
    }
}
