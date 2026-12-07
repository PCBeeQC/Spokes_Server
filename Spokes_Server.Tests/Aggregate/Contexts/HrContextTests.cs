namespace Spokes_Server.Tests.Aggregate.Contexts;

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Xunit;

public class HrContextTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly HrContext _context;
    private readonly CompanyProfileRepository _companyProfileRepo;

    public HrContextTests()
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
        _context = _serviceProvider.GetRequiredService<HrContext>();
        _companyProfileRepo = _serviceProvider.GetRequiredService<CompanyProfileRepository>();
    }

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    [Fact]
    public void Resolution_FromServiceProvider_ResolvesAndPopulatesAllRepositories()
    {
        Assert.NotNull(_context.Employees);
        Assert.NotNull(_context.Teams);
        Assert.NotNull(_context.CalendarEvents);
    }

    [Fact]
    public void Initialize_ExecutesWithoutExceptions()
    {
        var exception = Record.Exception(() => _context.Initialize());
        Assert.Null(exception);
    }

    [Fact]
    public void Constructor_WiresRepositories()
    {
        var manualContext = new HrContext(
            _context.Employees,
            _context.Teams,
            _context.CalendarEvents);

        Assert.Same(_context.Employees, manualContext.Employees);
        Assert.Same(_context.Teams, manualContext.Teams);
        Assert.Same(_context.CalendarEvents, manualContext.CalendarEvents);
    }
}
