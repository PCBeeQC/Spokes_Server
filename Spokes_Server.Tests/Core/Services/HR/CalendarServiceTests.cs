using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.HR;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.HR;

public class CalendarServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly CalendarService _service;
    private readonly ChatStateService _chatStateService;

    public CalendarServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_Calendar_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDataDir);

        var services = new ServiceCollection();
        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        services.AddSingleton<IConfiguration>(mockConfig.Object);

        services.AddLogging(builder => builder.AddConsole());
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();
        services.AddSingleton<ChatAuthorizationService>();
        services.AddSingleton<IChatAuthorizationService>(sp => sp.GetRequiredService<ChatAuthorizationService>());
        services.AddSingleton<IChatChannelAccessService>(sp => sp.GetRequiredService<ChatAuthorizationService>());
        services.AddSingleton<ChatStateService>();
        services.AddSingleton<CalendarService>();

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();
        _chatStateService = _serviceProvider.GetRequiredService<ChatStateService>();
        _service = _serviceProvider.GetRequiredService<CalendarService>();
        _db.Employees.Save(new Employee
        {
            Id = "test-admin",
            FirstName = "Test",
            LastName = "Admin",
            IsActive = true,
            IsAdmin = true
        });
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
    }

    [Fact]
    public void GetEventsForUser_FiltersUserAndTeamEvents()
    {
        // Arrange
        _db.Employees.Save(new Employee { Id = "emp-1", TeamId = "team-dev", IsActive = true, Permissions = [AppPermissions.Calendar.View] });
        _db.Employees.Save(new Employee { Id = "emp-99", IsActive = true, Permissions = [AppPermissions.Calendar.View] });
        var companyWide = new CalendarEvent { Id = "evt-1", Title = "All Hands", IsCompanyWide = true };
        var userEvent = new CalendarEvent { Id = "evt-2", Title = "User 1 Private", EmployeeId = "emp-1" };
        var attendeeEvent = new CalendarEvent { Id = "evt-3", Title = "Meeting", Attendees = ["emp-1", "emp-2"] };
        var teamEvent = new CalendarEvent { Id = "evt-4", Title = "Team Standup", InvitedTeamIds = ["team-dev"] };
        var otherUserEvent = new CalendarEvent { Id = "evt-5", Title = "Other Private", EmployeeId = "emp-99" };

        _service.SaveEvent(companyWide, "test-admin");
        _service.SaveEvent(userEvent, "test-admin");
        _service.SaveEvent(attendeeEvent, "test-admin");
        _service.SaveEvent(teamEvent, "test-admin");
        _service.SaveEvent(otherUserEvent, "test-admin");

        // Act
        var events = _service.GetEventsForUser("emp-1");

        // Assert
        var ids = events.Select(e => e.Id).ToHashSet();
        Assert.Contains("evt-1", ids);
        Assert.Contains("evt-2", ids);
        Assert.Contains("evt-3", ids);
        Assert.Contains("evt-4", ids);
        Assert.DoesNotContain("evt-5", ids);
    }

    [Fact]
    public void SaveEvent_GeneratesId_WhenMissing()
    {
        _db.Employees.Save(new Employee { Id = "emp-1", TeamId = "team-dev", IsActive = true, Permissions = [AppPermissions.Calendar.View] });
        var evt = new CalendarEvent { Title = "No Id Event", EmployeeId = "emp-1" };
        _service.SaveEvent(evt, "test-admin");

        Assert.False(string.IsNullOrWhiteSpace(evt.Id));
        var retrieved = _service.GetEventById(evt.Id);
        Assert.NotNull(retrieved);
        Assert.Equal("No Id Event", retrieved.Title);
    }

    [Fact]
    public void DeleteEvent_RemovesEventSuccessfully()
    {
        var evt = new CalendarEvent { Id = "evt-del", Title = "To Delete" };
        _service.SaveEvent(evt, "test-admin");

        Assert.NotNull(_service.GetEventById("evt-del"));

        _service.DeleteEvent("evt-del", "test-admin");
        Assert.Null(_service.GetEventById("evt-del"));
    }

    [Fact]
    public void UpdateUserCategories_SavesValidCategories()
    {
        var emp = new Employee { Id = "emp-cat-1", FirstName = "John", LastName = "Doe", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(emp);

        var categories = new List<CalendarCategory>
        {
            new() { Id = "c1", Name = "  Design  ", Color = "#ff0000" },
            new() { Id = "c2", Name = "Development", Color = "#00ff00" }
        };

        _service.UpdateUserCategories("emp-cat-1", categories);

        var updated = _db.Employees.GetById("emp-cat-1");
        Assert.NotNull(updated);
        Assert.Equal(2, updated.CalendarCategories.Count);
        Assert.Equal("Design", updated.CalendarCategories[0].Name);
    }

    [Fact]
    public void UpdateUserCategories_Fails_WhenCategoryNameIsEmpty()
    {
        var emp = new Employee { Id = "emp-cat-2", FirstName = "Jane", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(emp);

        var categories = new List<CalendarCategory>
        {
            new() { Id = "c1", Name = "   ", Color = "#ff0000" }
        };

        var result = _service.UpdateUserCategories("emp-cat-2", categories);
        Assert.False(result.IsSuccess);
        Assert.Equal("All categories must have a name.", result.ErrorMessage);
    }

    [Fact]
    public void GetEffectiveCategories_ReturnsDefault_WhenEmpty()
    {
        var emp = new Employee { Id = "emp-cat-3" };
        _db.Employees.Save(emp);

        var categories = _service.GetEffectiveCategories("emp-cat-3");
        Assert.NotEmpty(categories);
    }

    [Fact]
    public void RsvpToEvent_AddsAttendeeAndRaisesEvent()
    {
        _db.Employees.Save(new Employee { Id = "emp-rsvp-user", IsActive = true, Permissions = [AppPermissions.Calendar.View] });
        var evt = new CalendarEvent
        {
            Id = "evt-rsvp-1",
            Title = "Tech Talk",
            IsCompanyWide = true,
            Attendees = ["emp-initial"]
        };
        _service.SaveEvent(evt, "test-admin");

        CalendarEvent? eventUpdatedNotification = null;
        _chatStateService.CalendarEventUpdated += updated => eventUpdatedNotification = updated;

        var success = _service.RsvpToEvent("evt-rsvp-1", "emp-rsvp-user");
        Assert.True(success.IsSuccess);

        var retrieved = _service.GetEventById("evt-rsvp-1");
        Assert.NotNull(retrieved);
        Assert.Contains("emp-rsvp-user", retrieved.Attendees);
        Assert.NotNull(eventUpdatedNotification);
        Assert.Equal("evt-rsvp-1", eventUpdatedNotification.Id);

        // Second RSVP returns false (idempotent)
        var duplicateRsvp = _service.RsvpToEvent("evt-rsvp-1", "emp-rsvp-user");
        Assert.False(duplicateRsvp.IsSuccess);
    }

    [Fact]
    public void CancelRsvpEvent_RemovesAttendeeAndRaisesEvent()
    {
        _db.Employees.Save(new Employee { Id = "emp-user-1", IsActive = true, Permissions = [AppPermissions.Calendar.View] });
        var evt = new CalendarEvent
        {
            Id = "evt-cancel-1",
            Title = "Workshop",
            IsCompanyWide = true,
            Attendees = ["emp-user-1", "emp-user-2"]
        };
        _service.SaveEvent(evt, "test-admin");

        CalendarEvent? eventUpdatedNotification = null;
        _chatStateService.CalendarEventUpdated += updated => eventUpdatedNotification = updated;

        var success = _service.CancelRsvpEvent("evt-cancel-1", "emp-user-1");
        Assert.True(success.IsSuccess);

        var retrieved = _service.GetEventById("evt-cancel-1");
        Assert.NotNull(retrieved);
        Assert.DoesNotContain("emp-user-1", retrieved.Attendees);
        Assert.Contains("emp-user-2", retrieved.Attendees);
        Assert.NotNull(eventUpdatedNotification);

        // Cancel again returns false
        var duplicateCancel = _service.CancelRsvpEvent("evt-cancel-1", "emp-user-1");
        Assert.False(duplicateCancel.IsSuccess);
    }

    [Fact]
    public void UpdateUserCategories_CascadesRenameToExistingEvents()
    {
        var emp = new Employee { Id = "emp-cat-cascade", FirstName = "Alice", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(emp);

        var originalCategory = new CalendarCategory { Id = "cat-custom-1", Name = "Work Sprint", Color = "Primary" };
        _service.UpdateUserCategories("emp-cat-cascade", [originalCategory]);

        var evt = new CalendarEvent
        {
            Id = "evt-cascade-1",
            EmployeeId = "emp-cat-cascade",
            Title = "Sprint Planning",
            CategoryId = "cat-custom-1",
            Category = "Work Sprint",
            CategoryColor = "Primary"
        };
        _service.SaveEvent(evt, "test-admin");

        CalendarEvent? eventUpdatedNotification = null;
        _chatStateService.CalendarEventUpdated += updated => eventUpdatedNotification = updated;

        // Act - Rename category and change color
        var updatedCategory = new CalendarCategory { Id = "cat-custom-1", Name = "Deep Work Focus", Color = "Warning" };
        var result = _service.UpdateUserCategories("emp-cat-cascade", [updatedCategory]);

        // Assert
        Assert.True(result.IsSuccess);
        var reloadedEvt = _service.GetEventById("evt-cascade-1");
        Assert.NotNull(reloadedEvt);
        Assert.Equal("Deep Work Focus", reloadedEvt.Category);
        Assert.Equal("Warning", reloadedEvt.CategoryColor);
        Assert.NotNull(eventUpdatedNotification);
        Assert.Equal("evt-cascade-1", eventUpdatedNotification.Id);
    }

    [Fact]
    public void SaveEvent_AndDeleteEvent_NotifyChatStateService()
    {
        CalendarEvent? updatedEvent = null;
        string? deletedEventId = null;

        _chatStateService.CalendarEventUpdated += e => updatedEvent = e;
        _chatStateService.CalendarEventDeleted += id => deletedEventId = id;

        var evt = new CalendarEvent { Id = "evt-notify-1", Title = "Live Sync" };
        _service.SaveEvent(evt, "test-admin");

        Assert.NotNull(updatedEvent);
        Assert.Equal("evt-notify-1", updatedEvent.Id);

        _service.DeleteEvent("evt-notify-1", "test-admin");
        Assert.Equal("evt-notify-1", deletedEventId);
    }

    [Fact]
    public void SaveEvent_AndDeleteEvent_ThrowUnauthorizedAccessException_WhenActingUserIdIsMissing()
    {
        var owner = new Employee { Id = "emp-req-actor", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(owner);

        var newEvt = new CalendarEvent { Id = "evt-req-1", EmployeeId = owner.Id, Title = "Unauth Create" };
        Assert.Throws<UnauthorizedAccessException>(() => _service.SaveEvent(newEvt));
        Assert.Throws<UnauthorizedAccessException>(() => _service.SaveEvent(newEvt, "   "));

        _service.SaveEvent(newEvt, owner.Id);
        Assert.Throws<UnauthorizedAccessException>(() => _service.DeleteEvent("evt-req-1"));
        Assert.Throws<UnauthorizedAccessException>(() => _service.DeleteEvent("evt-req-1", ""));
        Assert.NotNull(_service.GetEventById("evt-req-1"));
    }

    [Fact]
    public void RsvpToEvent_BlocksPrivateAndUnauthorizedTeamEvents_AllowsPublicAndInvitedTeamEvents()
    {
        var owner = new Employee { Id = "emp-owner", FirstName = "Alice", TeamId = "team-a", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        var teamMate = new Employee { Id = "emp-teammate", FirstName = "Bob", TeamId = "team-a", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        var outsider = new Employee { Id = "emp-outsider", FirstName = "Mallory", TeamId = "team-b", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(owner);
        _db.Employees.Save(teamMate);
        _db.Employees.Save(outsider);

        var privateEvt = new CalendarEvent { Id = "evt-priv", EmployeeId = owner.Id, Title = "Private 1:1", IsCompanyWide = false };
        var teamEvt = new CalendarEvent { Id = "evt-team", EmployeeId = owner.Id, Title = "Team A Sync", InvitedTeamIds = ["team-a"] };
        var publicEvt = new CalendarEvent { Id = "evt-pub", EmployeeId = owner.Id, Title = "Town Hall", IsCompanyWide = true };
        _service.SaveEvent(privateEvt, "test-admin");
        _service.SaveEvent(teamEvt, "test-admin");
        _service.SaveEvent(publicEvt, "test-admin");

        // Outsider cannot RSVP to private or Team A event
        Assert.False(_service.RsvpToEvent("evt-priv", outsider.Id).IsSuccess);
        Assert.False(_service.RsvpToEvent("evt-team", outsider.Id).IsSuccess);

        // Teammate can RSVP to Team A event, and outsider can RSVP to company-wide event
        Assert.True(_service.RsvpToEvent("evt-team", teamMate.Id).IsSuccess);
        Assert.True(_service.RsvpToEvent("evt-pub", outsider.Id).IsSuccess);
    }

    [Fact]
    public void UpdateUserEventNotificationPreference_AllowsViewerToUpdateOwnPreferences_RejectsUnauthorizedUser()
    {
        var owner = new Employee { Id = "emp-owner-pref", FirstName = "Alice", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        var attendee = new Employee { Id = "emp-att-pref", FirstName = "Bob", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        var outsider = new Employee { Id = "emp-out-pref", FirstName = "Mallory", IsActive = true, Permissions = [AppPermissions.Calendar.View] };
        _db.Employees.Save(owner);
        _db.Employees.Save(attendee);
        _db.Employees.Save(outsider);

        var evt = new CalendarEvent
        {
            Id = "evt-pref-1",
            EmployeeId = owner.Id,
            Title = "Project Review",
            Attendees = [attendee.Id]
        };
        _service.SaveEvent(evt, "test-admin");

        // Outsider cannot mutate notification preferences on a private event
        var unauthorizedResult = _service.UpdateUserEventNotificationPreference("evt-pref-1", outsider.Id, isMuted: true);
        Assert.False(unauthorizedResult.IsSuccess);

        // Attendee can update their own mute/reminder preferences without full edit rights
        var validResult = _service.UpdateUserEventNotificationPreference("evt-pref-1", attendee.Id, isMuted: true, receiveEventReminders: false);
        Assert.True(validResult.IsSuccess);

        var updated = _service.GetEventById("evt-pref-1");
        Assert.NotNull(updated);
        Assert.True(updated.UserReminderPreferences.TryGetValue(attendee.Id, out var pref));
        Assert.True(pref!.IsMuted);
        Assert.False(pref.ReceiveEventReminders);
    }

    [Fact]
    public void DelegatedAdmins_DoNotReceiveCalendarAdminOverride_CannotAccessPrivateEvents_AndRespectCompanyWidePolicy()
    {
        var profile = _db.CompanyProfile.Get();
        profile.Privacy.AllowNonAdminsCompanyWideCalendar = false;
        _db.CompanyProfile.Save(profile);

        var fullAdmin = new Employee { Id = "emp-full-admin", FirstName = "Alex", IsActive = true, IsAdmin = true };
        var delegatedNoCal = new Employee
        {
            Id = "emp-del-nocal",
            FirstName = "Pat",
            IsActive = true,
            Permissions = [AppPermissions.Admin.ManageUsers, AppPermissions.Admin.ManageSettings]
        };
        var delegatedWithCal = new Employee
        {
            Id = "emp-del-cal",
            FirstName = "Sam",
            IsActive = true,
            Permissions = [AppPermissions.Admin.ManageUsers, AppPermissions.Calendar.View]
        };
        _db.Employees.Save(fullAdmin);
        _db.Employees.Save(delegatedNoCal);
        _db.Employees.Save(delegatedWithCal);

        var adminPrivateEvt = new CalendarEvent
        {
            Id = "evt-admin-priv",
            EmployeeId = fullAdmin.Id,
            Title = "Private Board Notes",
            IsCompanyWide = false
        };
        _service.SaveEvent(adminPrivateEvt, fullAdmin.Id);

        Assert.True(CalendarService.HasCalendarAdminOverride(fullAdmin));
        Assert.False(CalendarService.HasCalendarAdminOverride(delegatedNoCal));
        Assert.False(CalendarService.HasCalendarAdminOverride(delegatedWithCal));

        Assert.False(_service.CanUserViewEvent(adminPrivateEvt, delegatedNoCal));
        Assert.False(_service.CanUserViewEvent(adminPrivateEvt, delegatedWithCal));
        Assert.False(_service.CanUserEditEvent(adminPrivateEvt, delegatedNoCal));
        Assert.False(_service.CanUserEditEvent(adminPrivateEvt, delegatedWithCal));

        // Delegated admin cannot hijack or modify admin's private event, nor create company-wide events when restricted
        Assert.Throws<UnauthorizedAccessException>(() => _service.SaveEvent(new CalendarEvent
        {
            Id = adminPrivateEvt.Id,
            EmployeeId = delegatedWithCal.Id,
            Title = "Tampered",
            IsCompanyWide = true
        }, delegatedWithCal.Id));

        Assert.Throws<UnauthorizedAccessException>(() => _service.SaveEvent(new CalendarEvent
        {
            Id = "evt-del-cw",
            EmployeeId = delegatedWithCal.Id,
            Title = "Company Override Attempt",
            IsCompanyWide = true
        }, delegatedWithCal.Id));
    }

    [Fact]
    public void GetEventsForUser_IgnoresStaleCallerSuppliedTeamIds_AfterTeamRemoval()
    {
        var team = new Team { Id = "team-stale-check", Name = "Stale Team" };
        _db.Teams.Save(team);

        var member = new Employee
        {
            Id = "emp-team-removed",
            TeamId = team.Id,
            IsActive = true,
            Permissions = [AppPermissions.Calendar.View]
        };
        _db.Employees.Save(member);

        var teamEvt = new CalendarEvent
        {
            Id = "evt-team-only",
            EmployeeId = "test-admin",
            Title = "Team Only Sync",
            InvitedTeamIds = [team.Id]
        };
        _service.SaveEvent(teamEvt, "test-admin");

        Assert.Contains(_service.GetEventsForUser(member.Id), e => e.Id == teamEvt.Id);

        // Admin removes member from the team; server recomputes empty team membership
        member.TeamId = null;
        _db.Employees.Save(member);

        var afterRemoval = _service.GetEventsForUser(member.Id);
        Assert.DoesNotContain(afterRemoval, e => e.Id == teamEvt.Id);
    }

    [Fact]
    public void ShareEventWithChannel_GrantsChannelMemberViewAndRsvp_WithoutAddingToCalendarUntilRsvp()
    {
        var organizer = new Employee { Id = "emp-ch-org", FirstName = "Alex", LastName = "Tremblay", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var member = new Employee { Id = "emp-ch-mem", FirstName = "Sophie", LastName = "Martin", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var outsider = new Employee { Id = "emp-ch-out", FirstName = "Pat", LastName = "Labelle", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _db.Employees.Save(organizer);
        _db.Employees.Save(member);
        _db.Employees.Save(outsider);

        var groupChannel = new ChatChannel
        {
            Id = "chan-evt-rsvp",
            Name = "Friday Plans",
            ChannelType = ChatChannelType.Group,
            CreatedById = organizer.Id,
            ParticipantIds = [organizer.Id, member.Id]
        };
        _db.ChatChannels.Save(groupChannel);

        var evt = new CalendarEvent { Id = "evt-ch-1", EmployeeId = organizer.Id, Title = "Dinner Night", IsCompanyWide = false };
        _service.SaveEvent(evt, organizer.Id);

        // Before sharing: member cannot see or RSVP
        Assert.False(_service.CanUserViewEvent(evt, member));
        Assert.False(_service.RsvpToEvent(evt.Id, member.Id).IsSuccess);

        // Share with the group channel
        var shareResult = _service.ShareEventWithChannel(evt.Id, organizer.Id, groupChannel.Id);
        Assert.True(shareResult.IsSuccess);

        var sharedEvt = _service.GetEventById(evt.Id)!;
        Assert.Contains(groupChannel.Id, sharedEvt.SharedWithChannelIds);

        // Member can view the card, outsider cannot; member's personal calendar does NOT show it until RSVP
        Assert.True(_service.CanUserViewEvent(sharedEvt, member));
        Assert.False(_service.CanUserViewEvent(sharedEvt, outsider));
        Assert.DoesNotContain(_service.GetEventsForUser(member.Id), e => e.Id == evt.Id);

        // Once member clicks "I'm in!", event appears on their personal calendar
        Assert.True(_service.RsvpToEvent(evt.Id, member.Id).IsSuccess);
        Assert.Contains(_service.GetEventsForUser(member.Id), e => e.Id == evt.Id);

        // Cancelling RSVP removes it from their calendar while keeping chat card view access
        Assert.True(_service.CancelRsvpEvent(evt.Id, member.Id).IsSuccess);
        Assert.DoesNotContain(_service.GetEventsForUser(member.Id), e => e.Id == evt.Id);
        Assert.True(_service.CanUserViewEvent(_service.GetEventById(evt.Id), member));
    }

    [Fact]
    public void ShareEventWithChannel_RevokesNonAttendeeAccess_WhenRemovedFromPrivateChannel()
    {
        var organizer = new Employee { Id = "emp-rev-org", FirstName = "Alex", LastName = "One", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var member = new Employee { Id = "emp-rev-mem", FirstName = "Sam", LastName = "Two", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _db.Employees.Save(organizer);
        _db.Employees.Save(member);

        var privateGroup = new ChatChannel
        {
            Id = "chan-evt-priv",
            Name = "Secret Crew",
            ChannelType = ChatChannelType.Group,
            CreatedById = organizer.Id,
            ParticipantIds = [organizer.Id, member.Id]
        };
        _db.ChatChannels.Save(privateGroup);

        var evt = new CalendarEvent { Id = "evt-rev-1", EmployeeId = organizer.Id, Title = "Private Gathering" };
        _service.SaveEvent(evt, organizer.Id);
        Assert.True(_service.ShareEventWithChannel(evt.Id, organizer.Id, privateGroup.Id).IsSuccess);
        Assert.True(_service.CanUserViewEvent(_service.GetEventById(evt.Id), member));

        // Remove member from the private channel -> access and RSVP are immediately revoked
        privateGroup.ParticipantIds.Remove(member.Id);
        _db.ChatChannels.Save(privateGroup);

        Assert.False(_service.CanUserViewEvent(_service.GetEventById(evt.Id), member));
        Assert.False(_service.RsvpToEvent(evt.Id, member.Id).IsSuccess);
    }

    [Fact]
    public void ShareEventWithChannel_BlocksNonOwnerFromSharingPrivateEventToNewChannel()
    {
        var organizer = new Employee { Id = "emp-sec-org", FirstName = "Alex", LastName = "Org", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var member = new Employee { Id = "emp-sec-mem", FirstName = "Sam", LastName = "Mem", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _db.Employees.Save(organizer);
        _db.Employees.Save(member);

        var chanA = new ChatChannel { Id = "chan-sec-a", Name = "Chan A", ChannelType = ChatChannelType.General };
        var chanB = new ChatChannel { Id = "chan-sec-b", Name = "Chan B", ChannelType = ChatChannelType.General };
        _db.ChatChannels.Save(chanA);
        _db.ChatChannels.Save(chanB);

        var evt = new CalendarEvent { Id = "evt-sec-1", EmployeeId = organizer.Id, Title = "Organizer Event" };
        _service.SaveEvent(evt, organizer.Id);
        Assert.True(_service.ShareEventWithChannel(evt.Id, organizer.Id, chanA.Id).IsSuccess);

        // Non-owner re-mentioning in already-shared channel succeeds
        Assert.True(_service.ShareEventWithChannel(evt.Id, member.Id, chanA.Id).IsSuccess);

        // Non-owner attempting to share into a new channel is rejected
        var leakAttempt = _service.ShareEventWithChannel(evt.Id, member.Id, chanB.Id);
        Assert.False(leakAttempt.IsSuccess);
        Assert.Equal("FORBIDDEN", leakAttempt.Code);
        Assert.DoesNotContain(chanB.Id, _service.GetEventById(evt.Id)!.SharedWithChannelIds);
    }

    [Fact]
    public void RemoveDeletedChannelShares_AndScrubbedMentions_CleanUpChannelShare_PreservingExistingAttendees()
    {
        var organizer = new Employee { Id = "emp-cln-org", FirstName = "Alex", LastName = "Org", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var attendee = new Employee { Id = "emp-cln-att", FirstName = "Sam", LastName = "Att", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _db.Employees.Save(organizer);
        _db.Employees.Save(attendee);

        var chan1 = new ChatChannel { Id = "chan-cln-1", Name = "Chan 1", ChannelType = ChatChannelType.General };
        var chan2 = new ChatChannel { Id = "chan-cln-2", Name = "Chan 2", ChannelType = ChatChannelType.General };
        _db.ChatChannels.Save(chan1);
        _db.ChatChannels.Save(chan2);

        var evt = new CalendarEvent { Id = "evt-cln-1", EmployeeId = organizer.Id, Title = "Cleanup Event" };
        _service.SaveEvent(evt, organizer.Id);
        Assert.True(_service.ShareEventWithChannel(evt.Id, organizer.Id, chan1.Id).IsSuccess);
        Assert.True(_service.ShareEventWithChannel(evt.Id, organizer.Id, chan2.Id).IsSuccess);
        Assert.True(_service.RsvpToEvent(evt.Id, attendee.Id).IsSuccess);

        _service.RemoveChannelShareForScrubbedMentions(evt.Id, chan1.Id);
        var afterScrub = _service.GetEventById(evt.Id)!;
        Assert.DoesNotContain(chan1.Id, afterScrub.SharedWithChannelIds);
        Assert.Contains(chan2.Id, afterScrub.SharedWithChannelIds);
        Assert.Contains(attendee.Id, afterScrub.Attendees);

        _service.RemoveDeletedChannelShares(chan2.Id);
        var afterDelete = _service.GetEventById(evt.Id)!;
        Assert.Empty(afterDelete.SharedWithChannelIds);
        Assert.Contains(attendee.Id, afterDelete.Attendees);
        Assert.Contains(_service.GetEventsForUser(attendee.Id), e => e.Id == evt.Id);
    }

    [Fact]
    public void SaveEvent_PreservesExistingSharedWithChannelIds_WhenUpdatingFromStaleSnapshot()
    {
        var organizer = new Employee { Id = "emp-save-org", FirstName = "Alex", LastName = "Org", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var member = new Employee { Id = "emp-save-mem", FirstName = "Sam", LastName = "Mem", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        _db.Employees.Save(organizer);
        _db.Employees.Save(member);

        var channel = new ChatChannel { Id = "chan-save-1", Name = "Events", ChannelType = ChatChannelType.General };
        _db.ChatChannels.Save(channel);

        var evt = new CalendarEvent
        {
            Id = "evt-save-preserve-1",
            EmployeeId = organizer.Id,
            Title = "Original Title",
            Start = DateTime.Today.AddDays(3),
            End = DateTime.Today.AddDays(3).AddHours(1)
        };
        _service.SaveEvent(evt, organizer.Id);
        Assert.True(_service.ShareEventWithChannel(evt.Id, organizer.Id, channel.Id).IsSuccess);

        // Simulate saving a stale dialog clone whose SharedWithChannelIds is empty
        var staleClone = new CalendarEvent
        {
            Id = evt.Id,
            EmployeeId = organizer.Id,
            Title = "Updated Title",
            Start = evt.Start,
            End = evt.End,
            SharedWithChannelIds = []
        };
        _service.SaveEvent(staleClone, organizer.Id);

        var reloaded = _service.GetEventById(evt.Id)!;
        Assert.Equal("Updated Title", reloaded.Title);
        Assert.Contains(channel.Id, reloaded.SharedWithChannelIds);
        Assert.True(_service.CanUserViewEvent(reloaded, member));
    }

    [Fact]
    public void CanUserShareEventToChannel_EnforcesOwnershipAndServerWideRulesConsistently()
    {
        var organizer = new Employee { Id = "emp-can-org", FirstName = "Alex", LastName = "Org", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var attendee = new Employee { Id = "emp-can-att", FirstName = "Sam", LastName = "Att", IsActive = true, Permissions = [AppPermissions.Chat.Use, AppPermissions.Calendar.View] };
        var admin = new Employee { Id = "emp-can-adm", FirstName = "Pat", LastName = "Admin", IsActive = true, IsAdmin = true };
        _db.Employees.Save(organizer);
        _db.Employees.Save(attendee);
        _db.Employees.Save(admin);

        var chanA = new ChatChannel { Id = "chan-can-a", Name = "Chan A", ChannelType = ChatChannelType.General };
        var chanB = new ChatChannel { Id = "chan-can-b", Name = "Chan B", ChannelType = ChatChannelType.General };
        _db.ChatChannels.Save(chanA);
        _db.ChatChannels.Save(chanB);

        var privateEvt = new CalendarEvent
        {
            Id = "evt-can-priv",
            EmployeeId = organizer.Id,
            Title = "Private Dinner",
            Attendees = [attendee.Id]
        };
        _service.SaveEvent(privateEvt, organizer.Id);
        Assert.True(_service.ShareEventWithChannel(privateEvt.Id, organizer.Id, chanA.Id).IsSuccess);
        privateEvt = _service.GetEventById(privateEvt.Id)!;

        // Organizer & admin can share to a brand-new channel
        Assert.True(_service.CanUserShareEventToChannel(privateEvt, organizer, chanB.Id));
        Assert.True(_service.CanUserShareEventToChannel(privateEvt, admin, chanB.Id));

        // Non-owner attendee can re-mention in already-shared chanA, but NOT share to new chanB
        Assert.True(_service.CanUserShareEventToChannel(privateEvt, attendee, chanA.Id));
        Assert.False(_service.CanUserShareEventToChannel(privateEvt, attendee, chanB.Id));

        // True server-wide event can be mentioned by any calendar viewer in any accessible channel
        var serverWideEvt = new CalendarEvent
        {
            Id = "evt-can-wide",
            EmployeeId = admin.Id,
            Title = "All Hands",
            IsCompanyWide = true
        };
        _service.SaveEvent(serverWideEvt, admin.Id);
        Assert.True(_service.CanUserShareEventToChannel(serverWideEvt, attendee, chanB.Id));
        Assert.True(_service.ShareEventWithChannel(serverWideEvt.Id, attendee.Id, chanB.Id).IsSuccess);
    }
}
