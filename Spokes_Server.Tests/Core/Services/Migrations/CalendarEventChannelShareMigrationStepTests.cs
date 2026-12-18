using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.HR;
using Spokes_Server.Core.Services.Migrations;
using Spokes_Server.Core.Services.Security;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Migrations;

public class CalendarEventChannelShareMigrationStepTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ServiceProvider _sp;
    private readonly DiskPersistenceService _persistence;
    private readonly IConfiguration _config;
    private readonly CommunicationContext _commContext;
    private readonly HrContext _hrContext;
    private readonly CoreContext _coreContext;
    private readonly UserPrivacyService _privacy;

    public CalendarEventChannelShareMigrationStepTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SpokesCalShareMigTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var services = new ServiceCollection();
        var configMock = new Mock<IConfiguration>();
        configMock.Setup(c => c["DataPath"]).Returns(_tempDir);
        configMock.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        _config = configMock.Object;

        services.AddSingleton(_config);
        services.AddLogging();
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();
        services.AddSingleton<UserPrivacyService>();
        services.AddSingleton<IUserPrivacyService>(sp => sp.GetRequiredService<UserPrivacyService>());

        _sp = services.BuildServiceProvider();
        _persistence = _sp.GetRequiredService<DiskPersistenceService>();
        _commContext = _sp.GetRequiredService<CommunicationContext>();
        _hrContext = _sp.GetRequiredService<HrContext>();
        _coreContext = _sp.GetRequiredService<CoreContext>();
        _privacy = _sp.GetRequiredService<UserPrivacyService>();
    }

    public void Dispose()
    {
        _sp.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    [Fact]
    public async Task ExecuteAsync_BackfillsAuthorizedHistoricalEventShares_AndPersistsAcrossReload()
    {
        var organizer = new Employee { Id = "emp-mig-org", FirstName = "Alex", LastName = "Tremblay", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var member = new Employee { Id = "emp-mig-mem", FirstName = "Sophie", LastName = "Martin", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var admin = new Employee { Id = "emp-mig-adm", FirstName = "Pat", LastName = "Admin", IsActive = true, IsAdmin = true };
        _hrContext.Employees.Save(organizer);
        _hrContext.Employees.Save(member);
        _hrContext.Employees.Save(admin);

        var chan1 = new ChatChannel { Id = "chan-mig-1", Name = "General", ChannelType = ChatChannelType.General };
        var chan2 = new ChatChannel { Id = "chan-mig-2", Name = "Plans", ChannelType = ChatChannelType.General };
        _commContext.ChatChannels.Save(chan1);
        _commContext.ChatChannels.Save(chan2);

        // Legacy event posted before SharedWithChannelIds existed (SharedWithChannelIds is empty)
        var legacyEvt = new CalendarEvent
        {
            Id = "evt-legacy-1",
            EmployeeId = organizer.Id,
            Title = "New Year Gathering",
            Start = DateTime.Today.AddDays(10),
            End = DateTime.Today.AddDays(10).AddHours(2),
            Attendees = [organizer.Id],
            SharedWithChannelIds = []
        };
        var adminSharedEvt = new CalendarEvent
        {
            Id = "evt-legacy-admin",
            EmployeeId = organizer.Id,
            Title = "Admin Shared Event",
            Start = DateTime.Today.AddDays(12),
            End = DateTime.Today.AddDays(12).AddHours(1),
            SharedWithChannelIds = []
        };
        var deletedMsgEvt = new CalendarEvent
        {
            Id = "evt-deleted-msg",
            EmployeeId = organizer.Id,
            Title = "Deleted Post Event",
            Start = DateTime.Today.AddDays(14),
            End = DateTime.Today.AddDays(14).AddHours(1),
            SharedWithChannelIds = []
        };
        _hrContext.CalendarEvents.Save(legacyEvt);
        _hrContext.CalendarEvents.Save(adminSharedEvt);
        _hrContext.CalendarEvents.Save(deletedMsgEvt);

        // 1. Organizer posted legacyEvt in chan1
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-org-1",
            ChannelId = chan1.Id,
            SenderId = organizer.Id,
            Content = "Join us!",
            MentionedEventIds = [legacyEvt.Id]
        });

        // 2. Non-owner member mentioned legacyEvt in chan2 -> MUST NOT leak share to chan2
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-unauth-2",
            ChannelId = chan2.Id,
            SenderId = member.Id,
            Content = "Unauthorized forward",
            MentionedEventIds = [legacyEvt.Id]
        });

        // 3. Admin posted adminSharedEvt in chan2 -> MUST backfill
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-admin-3",
            ChannelId = chan2.Id,
            SenderId = admin.Id,
            Content = "Admin announcement",
            MentionedEventIds = [adminSharedEvt.Id]
        });

        // 4. Deleted message mentioning deletedMsgEvt -> MUST NOT backfill
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-deleted-4",
            ChannelId = chan1.Id,
            SenderId = organizer.Id,
            IsDeleted = true,
            MentionedEventIds = [deletedMsgEvt.Id]
        });

        // 5. Message in a deleted/non-existent channel -> MUST NOT backfill
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-orphan-5",
            ChannelId = "chan-does-not-exist",
            SenderId = organizer.Id,
            Content = "Orphaned",
            MentionedEventIds = [deletedMsgEvt.Id]
        });

        var step = new CalendarEventChannelShareMigrationStep(_commContext, _hrContext, _privacy);
        await step.ExecuteAsync();
        await _persistence.FlushAllAsync();

        // Reload from disk via a fresh repository to verify persistence
        var freshRepo = new CalendarEventRepository(_persistence, _config);
        var reloadedLegacy = freshRepo.GetById(legacyEvt.Id)!;
        Assert.Contains(chan1.Id, reloadedLegacy.SharedWithChannelIds);
        Assert.DoesNotContain(chan2.Id, reloadedLegacy.SharedWithChannelIds);

        var reloadedAdminShared = freshRepo.GetById(adminSharedEvt.Id)!;
        Assert.Contains(chan2.Id, reloadedAdminShared.SharedWithChannelIds);

        var reloadedDeleted = freshRepo.GetById(deletedMsgEvt.Id)!;
        Assert.Empty(reloadedDeleted.SharedWithChannelIds);

        // Verify member in chan1 can now view legacyEvt via CalendarService
        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext, _privacy, null, _coreContext.Silos);
        var calendarSvc = new CalendarService(_hrContext, _coreContext, new ChatStateService(), null, chatAuth, _privacy);
        Assert.True(calendarSvc.CanUserViewEvent(reloadedLegacy, member));

        // Re-running migration is idempotent (no duplicate channel IDs)
        await step.ExecuteAsync();
        await _persistence.FlushAllAsync();
        var afterSecondRun = new CalendarEventRepository(_persistence, _config).GetById(legacyEvt.Id)!;
        Assert.Single(afterSecondRun.SharedWithChannelIds);
    }

    [Fact]
    public async Task ExecuteAsync_RespectsStrictCrossSiloPrivacySetting()
    {
        var siloA = new Silo { Id = "silo-a", Name = "Family" };
        var siloB = new Silo { Id = "silo-b", Name = "Friends" };
        _coreContext.Silos.Save(siloA);
        _coreContext.Silos.Save(siloB);

        var profile = _coreContext.CompanyProfile.Get();
        profile.Privacy.AllowCrossSiloSharedContent = false;
        _coreContext.CompanyProfile.Save(profile);

        var organizer = new Employee { Id = "emp-silo-org", FirstName = "Carol", LastName = "Bridge", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _hrContext.Employees.Save(organizer);

        var chanA = new ChatChannel { Id = "chan-silo-a", Name = "Family Chat", ChannelType = ChatChannelType.General, SiloId = siloA.Id };
        var chanB = new ChatChannel { Id = "chan-silo-b", Name = "Friends Chat", ChannelType = ChatChannelType.General, SiloId = siloB.Id };
        _commContext.ChatChannels.Save(chanA);
        _commContext.ChatChannels.Save(chanB);

        var familyEvt = new CalendarEvent
        {
            Id = "evt-family-only",
            EmployeeId = organizer.Id,
            Title = "Family Dinner",
            SharedSiloIds = [siloA.Id],
            SiloId = siloA.Id
        };
        _hrContext.CalendarEvents.Save(familyEvt);

        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-silo-ok",
            ChannelId = chanA.Id,
            SenderId = organizer.Id,
            MentionedEventIds = [familyEvt.Id]
        });
        _commContext.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-silo-cross",
            ChannelId = chanB.Id,
            SenderId = organizer.Id,
            MentionedEventIds = [familyEvt.Id]
        });

        var step = new CalendarEventChannelShareMigrationStep(_commContext, _hrContext, _privacy);
        await step.ExecuteAsync();
        await _persistence.FlushAllAsync();

        var reloaded = new CalendarEventRepository(_persistence, _config).GetById(familyEvt.Id)!;
        Assert.Contains(chanA.Id, reloaded.SharedWithChannelIds);
        Assert.DoesNotContain(chanB.Id, reloaded.SharedWithChannelIds);
    }
}
