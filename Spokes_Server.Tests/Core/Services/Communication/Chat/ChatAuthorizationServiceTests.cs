using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class ChatAuthorizationServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly DiskPersistenceService _writer;
    private readonly ChatChannelRepository _channels;
    private readonly TeamRepository _teams;
    private readonly EmployeeRepository _employees;
    private readonly Mock<IChatProjectAccessProvider> _mockProjectAccess;
    private readonly ChatAuthorizationService _authService;

    public ChatAuthorizationServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_ChatAuth_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } };
        var config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

        var mockLogger = new Mock<ILogger<DiskPersistenceService>>();
        _writer = new DiskPersistenceService(mockLogger.Object);

        _channels = new ChatChannelRepository(_writer, config);
        _teams = new TeamRepository(_writer, config);
        _employees = new EmployeeRepository(_writer, config);
        _mockProjectAccess = new Mock<IChatProjectAccessProvider>();
        _mockProjectAccess.Setup(p => p.GetUserProjectIds(It.IsAny<Employee>())).Returns([]);

        _authService = new ChatAuthorizationService(
            new CommunicationContext(_channels, null!, null!, null!, null!, null!),
            new HrContext(_employees, _teams, null!),
            projectAccess: _mockProjectAccess.Object);
    }

    public void Dispose()
    {
        _writer.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }

    private Employee CreateEmployee(string id, bool isAdmin = false, string? teamId = null, bool isActive = true, bool isSuspended = false, List<string>? permissions = null)
    {
        var emp = new Employee
        {
            Id = id,
            FirstName = "User",
            LastName = id,
            IsAdmin = isAdmin,
            TeamId = teamId,
            IsActive = isActive,
            IsSuspended = isSuspended,
            Permissions = permissions ?? [AppPermissions.Chat.Use]
        };
        _employees.Save(emp);
        return emp;
    }


    #region CanUserAccessChannel Tests

    [Fact]
    public void CanUserAccessChannel_InactiveOrBanned_ReturnsFalse_WhileSuspendedAllowsReadOnlyAndBlocksWrites()
    {
        var inactiveEmp = CreateEmployee("inactive_1", isActive: false);
        var bannedEmp = CreateEmployee("banned_1");
        bannedEmp.IsBanned = true;
        _employees.Save(bannedEmp);

        var suspendedEmp = CreateEmployee("suspended_1", isAdmin: true, isSuspended: true);
        var channel = new ChatChannel
        {
            Id = "c1",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true,
            CreatedById = suspendedEmp.Id
        };
        _channels.Save(channel);

        var ownMessage = new ChatMessage
        {
            Id = "m1",
            ChannelId = channel.Id,
            SenderId = suspendedEmp.Id,
            Content = "Hello"
        };

        Assert.False(_authService.CanUserAccessChannel(channel, inactiveEmp));
        Assert.False(_authService.CanUserAccessChannel(channel, bannedEmp));
        Assert.Empty(_authService.GetChannelsForUser(inactiveEmp.Id));
        Assert.Empty(_authService.GetChannelsForUser(bannedEmp.Id));

        // Suspended users retain read-only channel access
        Assert.True(_authService.CanUserAccessChannel(channel, suspendedEmp));
        Assert.Contains(_authService.GetChannelsForUser(suspendedEmp.Id), c => c.Id == channel.Id);

        // All write / management checks are strictly blocked for suspended users (even if IsAdmin)
        Assert.False(_authService.CanUserPostToChannel(channel, suspendedEmp));
        Assert.False(_authService.CanUserModifyMessage(ownMessage, channel, suspendedEmp));
        Assert.False(_authService.CanUserDeleteMessage(ownMessage, channel, suspendedEmp));
        Assert.False(_authService.CanUserManageChannel(channel, suspendedEmp));
        Assert.False(_authService.CanUserDeleteChannel(channel, suspendedEmp));
    }

    [Fact]
    public void CanUserAccessChannel_Admin_ReturnsFalseForGroupChannel_WhenNotParticipant()
    {
        var admin = CreateEmployee("admin_1", isAdmin: true);
        var secretChannel = new ChatChannel
        {
            Id = "secret_group",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = new List<string> { "other_user" }
        };
        _channels.Save(secretChannel);

        Assert.False(_authService.CanUserAccessChannel(secretChannel, admin));
    }

    [Fact]
    public void CanUserAccessChannel_Admin_ReturnsFalseForDirectMessage_WhenNotParticipant()
    {
        var admin = CreateEmployee("admin_1", isAdmin: true);
        var directChannel = new ChatChannel
        {
            Id = "dm_1",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "user_a", "user_b" }
        };
        _channels.Save(directChannel);

        Assert.False(_authService.CanUserAccessChannel(directChannel, admin));
    }

    [Fact]
    public void CanUserAccessChannel_Admin_ReturnsTrueForDirectMessage_WhenParticipant()
    {
        var admin = CreateEmployee("admin_1", isAdmin: true);
        var directChannel = new ChatChannel
        {
            Id = "dm_admin",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = new List<string> { "admin_1", "user_b" }
        };
        _channels.Save(directChannel);

        Assert.True(_authService.CanUserAccessChannel(directChannel, admin));
    }

    [Fact]
    public void CanUserAccessChannel_Admin_ReturnsTrueForGeneralAndTeamChannels()
    {
        var admin = CreateEmployee("admin_1", isAdmin: true);
        var generalChannel = new ChatChannel
        {
            Id = "gen_restricted",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = false,
            ParticipantIds = new List<string> { "other_user" }
        };
        _channels.Save(generalChannel);

        var teamChannel = new ChatChannel
        {
            Id = "team_channel",
            ChannelType = ChatChannelType.Team,
            LinkedEntityId = "other_team"
        };
        _channels.Save(teamChannel);

        Assert.True(_authService.CanUserAccessChannel(generalChannel, admin));
        Assert.True(_authService.CanUserAccessChannel(teamChannel, admin));
    }

    [Fact]
    public void CanUserAccessChannel_GeneralChannel_DefaultGeneral_ReturnsTrue()
    {
        var emp = CreateEmployee("emp_gen");
        var channel = new ChatChannel { Id = "gen_1", ChannelType = ChatChannelType.General, IsDefaultGeneral = true };
        _channels.Save(channel);

        Assert.True(_authService.CanUserAccessChannel(channel, emp));
    }

    [Fact]
    public void CanUserAccessChannel_GeneralChannel_Restricted_RespectsParticipantAndTeam()
    {
        var empInList = CreateEmployee("emp_in_list");
        var empInTeam = CreateEmployee("emp_in_team", teamId: "team_allowed");
        var empExcluded = CreateEmployee("emp_excluded", teamId: "other_team");

        var restrictedChannel = new ChatChannel
        {
            Id = "gen_restricted",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = false,
            ParticipantIds = new List<string> { empInList.Id },
            AllowedTeamIds = new List<string> { "team_allowed" }
        };
        _channels.Save(restrictedChannel);

        Assert.True(_authService.CanUserAccessChannel(restrictedChannel, empInList));
        Assert.True(_authService.CanUserAccessChannel(restrictedChannel, empInTeam));
        Assert.False(_authService.CanUserAccessChannel(restrictedChannel, empExcluded));
    }

    [Fact]
    public void CanUserAccessChannel_DirectAndGroup_ParticipantAndCreator_ReturnsTrue()
    {
        var creator = CreateEmployee("creator_1");
        var participant = CreateEmployee("participant_1");
        var stranger = CreateEmployee("stranger_1");

        var groupChannel = new ChatChannel
        {
            Id = "group_1",
            ChannelType = ChatChannelType.Group,
            CreatedById = creator.Id,
            ParticipantIds = new List<string> { participant.Id }
        };
        _channels.Save(groupChannel);

        Assert.True(_authService.CanUserAccessChannel(groupChannel, creator));
        Assert.True(_authService.CanUserAccessChannel(groupChannel, participant));
        Assert.False(_authService.CanUserAccessChannel(groupChannel, stranger));
    }

    [Fact]
    public void CanUserAccessChannel_TeamChannel_MemberAndLeader_ReturnsTrue()
    {
        var teamId = "dev_team";
        var leader = CreateEmployee("leader_1");
        var member = CreateEmployee("member_1", teamId: teamId);
        var outsider = CreateEmployee("outsider_1");

        var team = new Team
        {
            Id = teamId,
            Name = "Dev Team",
            LeaderId = leader.Id
        };
        _teams.Save(team);

        var teamChannel = new ChatChannel
        {
            Id = "team_chan_1",
            ChannelType = ChatChannelType.Team,
            LinkedEntityId = teamId
        };
        _channels.Save(teamChannel);

        Assert.True(_authService.CanUserAccessChannel(teamChannel, member));
        Assert.True(_authService.CanUserAccessChannel(teamChannel, leader));
        Assert.False(_authService.CanUserAccessChannel(teamChannel, outsider));
    }

    [Fact]
    public void CanUserAccessChannel_ProjectChannel_DelegatesToProjectAccessProvider_AndForwardsTeamIds()
    {
        var member = CreateEmployee("proj_member", permissions: [AppPermissions.Chat.Use]);
        var teamMember = CreateEmployee("proj_team_member", teamId: "arch_team", permissions: [AppPermissions.Chat.Use]);
        var nonMember = CreateEmployee("proj_non_member", permissions: [AppPermissions.Chat.Use]);

        _mockProjectAccess
            .Setup(p => p.CanUserAccessProject(It.IsAny<Employee>(), "proj_1", It.IsAny<IEnumerable<string>?>()))
            .Returns((Employee emp, string _, IEnumerable<string>? teamIds) =>
                emp.Id == member.Id || (teamIds != null && teamIds.Contains("arch_team")));

        var projectChannel = new ChatChannel
        {
            Id = "proj_chan_1",
            ChannelType = ChatChannelType.Project,
            LinkedEntityId = "proj_1"
        };
        _channels.Save(projectChannel);

        Assert.True(_authService.CanUserAccessChannel(projectChannel, member));
        Assert.True(_authService.CanUserAccessChannel(projectChannel, teamMember));
        Assert.False(_authService.CanUserAccessChannel(projectChannel, nonMember));

        // Without a registered project access provider (standalone Family edition), project channels fail closed
        var familyOnlyAuth = new ChatAuthorizationService(
            new CommunicationContext(_channels, null!, null!, null!, null!, null!),
            new HrContext(_employees, _teams, null!));
        Assert.False(familyOnlyAuth.CanUserAccessChannel(projectChannel, member));
    }

    [Fact]
    public void CanUserAccessChannel_ProjectChannel_LacksChatUsePermission_ReturnsFalseWithoutCallingProvider()
    {
        var memberNoPerm = CreateEmployee("proj_member_no_perm", permissions: []);
        _mockProjectAccess
            .Setup(p => p.CanUserAccessProject(memberNoPerm, "proj_no_perm", It.IsAny<IEnumerable<string>?>()))
            .Returns(true);

        var projectChannel = new ChatChannel
        {
            Id = "proj_chan_no_perm",
            ChannelType = ChatChannelType.Project,
            LinkedEntityId = "proj_no_perm"
        };
        _channels.Save(projectChannel);

        Assert.False(_authService.CanUserAccessChannel(projectChannel, memberNoPerm));
    }

    [Fact]
    public void GetUserProjectIds_DelegatesToProjectAccessProvider_AndReturnsEmptyWithoutProvider()
    {
        var pm = CreateEmployee("user_pm", permissions: [AppPermissions.Chat.Use]);
        var userNoProjects = CreateEmployee("user_no_projects", permissions: [AppPermissions.Chat.Use]);

        _mockProjectAccess.Setup(p => p.GetUserProjectIds(pm)).Returns(["p1", "p2"]);
        _mockProjectAccess.Setup(p => p.GetUserProjectIds(userNoProjects)).Returns([]);

        var pmProjectIds = _authService.GetUserProjectIds(pm);
        Assert.Contains("p1", pmProjectIds);
        Assert.Contains("p2", pmProjectIds);

        var emptyProjectIds = _authService.GetUserProjectIds(userNoProjects);
        Assert.Empty(emptyProjectIds);

        var familyOnlyAuth = new ChatAuthorizationService(
            new CommunicationContext(_channels, null!, null!, null!, null!, null!),
            new HrContext(_employees, _teams, null!));
        Assert.Empty(familyOnlyAuth.GetUserProjectIds(pm));
    }


    #endregion

    #region CanUserPostToChannel Tests

    [Fact]
    public void CanUserPostToChannel_NonAnnouncementChannel_ReturnsTrue()
    {
        var emp = CreateEmployee("emp_poster");
        var channel = new ChatChannel
        {
            Id = "chan_open",
            ChannelType = ChatChannelType.General,
            IsAnnouncementOnly = false
        };
        _channels.Save(channel);

        Assert.True(_authService.CanUserPostToChannel(channel, emp));
    }

    [Fact]
    public void CanUserPostToChannel_AnnouncementChannel_AdminAndAllowedPoster_ReturnsTrue()
    {
        var admin = CreateEmployee("admin_poster", isAdmin: true);
        var allowedUser = CreateEmployee("allowed_user");
        var allowedTeamUser = CreateEmployee("allowed_team_user", teamId: "news_team");
        var regularUser = CreateEmployee("regular_user");

        var announcementChannel = new ChatChannel
        {
            Id = "ann_chan",
            ChannelType = ChatChannelType.General,
            IsAnnouncementOnly = true,
            AllowedPostUserIds = new List<string> { allowedUser.Id },
            AllowedPostTeamIds = new List<string> { "news_team" }
        };
        _channels.Save(announcementChannel);

        Assert.True(_authService.CanUserPostToChannel(announcementChannel, admin));
        Assert.True(_authService.CanUserPostToChannel(announcementChannel, allowedUser));
        Assert.True(_authService.CanUserPostToChannel(announcementChannel, allowedTeamUser));
        Assert.False(_authService.CanUserPostToChannel(announcementChannel, regularUser));
    }

    #endregion

    #region CanUserModifyMessage Tests

    [Fact]
    public void CanUserModifyMessage_AuthorWithAccess_ReturnsTrue()
    {
        var author = CreateEmployee("author_1");
        var channel = new ChatChannel
        {
            Id = "chan_edit_1",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_1",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "Original text"
        };

        Assert.True(_authService.CanUserModifyMessage(message, channel, author));
    }

    [Fact]
    public void CanUserModifyMessage_NonAuthor_ReturnsFalse()
    {
        var author = CreateEmployee("author_2");
        var imposter = CreateEmployee("imposter_2");
        var channel = new ChatChannel
        {
            Id = "chan_edit_2",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_2",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "Original text"
        };

        Assert.False(_authService.CanUserModifyMessage(message, channel, imposter));
    }

    [Fact]
    public void CanUserModifyMessage_AuthorRevokedFromChannel_ReturnsFalse()
    {
        var author = CreateEmployee("author_revoked");
        // Author was previously in group, but has now been removed
        var groupChannel = new ChatChannel
        {
            Id = "group_revoked",
            ChannelType = ChatChannelType.Group,
            CreatedById = "other_creator",
            ParticipantIds = new List<string> { "other_creator", "someone_else" } // author not in list
        };
        _channels.Save(groupChannel);

        var message = new ChatMessage
        {
            Id = "msg_revoked",
            ChannelId = groupChannel.Id,
            SenderId = author.Id,
            Content = "Message before removal"
        };

        Assert.False(_authService.CanUserModifyMessage(message, groupChannel, author));
    }

    [Fact]
    public void CanUserModifyMessage_AuthorInAnnouncementChannelWithoutPostAccess_ReturnsFalse()
    {
        var author = CreateEmployee("author_ann_no_post");
        var channel = new ChatChannel
        {
            Id = "ann_no_edit",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true,
            IsAnnouncementOnly = true,
            AllowedPostUserIds = new List<string> { "only_designated_spokesperson" }
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_ann_1",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "Announcement"
        };

        Assert.False(_authService.CanUserModifyMessage(message, channel, author));
    }

    #endregion

    #region CanUserDeleteMessage Tests

    [Fact]
    public void CanUserDeleteMessage_AuthorWithAccess_ReturnsTrue()
    {
        var author = CreateEmployee("author_del");
        var channel = new ChatChannel
        {
            Id = "chan_del_1",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_del_1",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "To be deleted"
        };

        Assert.True(_authService.CanUserDeleteMessage(message, channel, author));
    }

    [Fact]
    public void CanUserDeleteMessage_NonAuthorRegularUser_ReturnsFalse()
    {
        var author = CreateEmployee("author_del_2");
        var otherUser = CreateEmployee("other_del_2");
        var channel = new ChatChannel
        {
            Id = "chan_del_2",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_del_2",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "To be deleted"
        };

        Assert.False(_authService.CanUserDeleteMessage(message, channel, otherUser));
    }

    [Fact]
    public void CanUserDeleteMessage_AdminAndModerator_ReturnsTrue()
    {
        var author = CreateEmployee("author_del_3");
        var admin = CreateEmployee("admin_del_3", isAdmin: true);
        var moderator = CreateEmployee("mod_del_3");
        moderator.Permissions.Add(AppPermissions.Chat.Moderator);
        _employees.Save(moderator);

        var channel = new ChatChannel
        {
            Id = "chan_del_3",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true
        };
        _channels.Save(channel);

        var message = new ChatMessage
        {
            Id = "msg_del_3",
            ChannelId = channel.Id,
            SenderId = author.Id,
            Content = "Inappropriate content"
        };

        Assert.True(_authService.CanUserDeleteMessage(message, channel, admin));
        Assert.True(_authService.CanUserDeleteMessage(message, channel, moderator));
    }

    [Fact]
    public void CanUserDeleteMessage_AuthorRevokedFromChannel_ReturnsFalse()
    {
        var author = CreateEmployee("author_del_revoked");
        var groupChannel = new ChatChannel
        {
            Id = "group_del_revoked",
            ChannelType = ChatChannelType.Group,
            CreatedById = "someone_else",
            ParticipantIds = new List<string> { "someone_else" }
        };
        _channels.Save(groupChannel);

        var message = new ChatMessage
        {
            Id = "msg_del_revoked",
            ChannelId = groupChannel.Id,
            SenderId = author.Id,
            Content = "Old message"
        };

        Assert.False(_authService.CanUserDeleteMessage(message, groupChannel, author));
    }

    #endregion

    #region IChatChannelAccessService Implementation Tests

    [Fact]
    public void GetChannelsForUser_NonExistentUser_ReturnsEmpty()
    {
        var channels = _authService.GetChannelsForUser("non_existent_user_id");
        Assert.Empty(channels);
    }

    [Fact]
    public void GetChannelsForUser_FiltersArchivedChannels_UnlessUserHasArchivePermission()
    {
        var regularUser = CreateEmployee("user_regular");
        _employees.Save(regularUser);

        var archivist = CreateEmployee("user_archivist");
        archivist.Permissions.Add(AppPermissions.Chat.ViewArchive);
        _employees.Save(archivist);

        var activePublic = new ChatChannel
        {
            Id = "chan_active_pub",
            Name = "Active Public",
            ChannelType = ChatChannelType.General,
            IsArchived = false
        };
        var archivedPublic = new ChatChannel
        {
            Id = "chan_archived_pub",
            Name = "Archived Public",
            ChannelType = ChatChannelType.General,
            IsArchived = true
        };
        _channels.Save(activePublic);
        _channels.Save(archivedPublic);

        var regularChannels = _authService.GetChannelsForUser(regularUser.Id);
        Assert.Contains(regularChannels, c => c.Id == activePublic.Id);
        Assert.DoesNotContain(regularChannels, c => c.Id == archivedPublic.Id);

        var archivistChannels = _authService.GetChannelsForUser(archivist.Id);
        Assert.Contains(archivistChannels, c => c.Id == activePublic.Id);
        Assert.Contains(archivistChannels, c => c.Id == archivedPublic.Id);
    }

    [Fact]
    public void GetUsersForChannel_ReturnsOnlyActiveUsersWithAccess()
    {
        var activeUser = CreateEmployee("active_user_for_chan", isActive: true);
        var inactiveUser = CreateEmployee("inactive_user_for_chan", isActive: false);
        _employees.Save(activeUser);
        _employees.Save(inactiveUser);

        var groupChannel = new ChatChannel
        {
            Id = "group_chan_users_test",
            ChannelType = ChatChannelType.Group,
            CreatedById = activeUser.Id,
            ParticipantIds = new List<string> { activeUser.Id, inactiveUser.Id }
        };
        _channels.Save(groupChannel);

        var userIds = _authService.GetUsersForChannel(groupChannel.Id);
        Assert.Contains(activeUser.Id, userIds);
        Assert.DoesNotContain(inactiveUser.Id, userIds);
    }

    [Fact]
    public void GetUsersForChannel_InvalidChannelId_ReturnsEmpty()
    {
        var resultEmpty = _authService.GetUsersForChannel("");
        var resultNonExistent = _authService.GetUsersForChannel("non_existent_channel");

        Assert.Empty(resultEmpty);
        Assert.Empty(resultNonExistent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Constructor_NullDependency_ThrowsArgumentNullException(int nullIndex)
    {
        var commCtx = new CommunicationContext(_channels, null!, null!, null!, null!, null!);
        var hrCtx = new HrContext(_employees, _teams, null!);
        Assert.Throws<ArgumentNullException>(() => new ChatAuthorizationService(
            nullIndex == 0 ? null! : commCtx,
            nullIndex == 1 ? null! : hrCtx));
    }

    #endregion

    #region Privacy Policy Enforcement

    [Fact]
    public void CanUserAccessChannel_PublicGeneral_WhenPrivacyPolicyBlocks_ReturnsFalse()
    {
        var mockPrivacy = new Mock<IUserPrivacyService>();
        var admin = CreateEmployee("admin-user", isAdmin: true);
        var regular = CreateEmployee("regular-user", isAdmin: false);

        var publicGeneral = new ChatChannel
        {
            Id = "gen-1",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true,
            AllowedTeamIds = [],
            ParticipantIds = [],
            IsAnnouncementOnly = false
        };
        _channels.Save(publicGeneral);

        mockPrivacy.Setup(p => p.CanAccessPublicChannel(publicGeneral, admin)).Returns(false);
        mockPrivacy.Setup(p => p.CanAccessPublicChannel(publicGeneral, regular)).Returns(false);

        var authServiceWithPrivacy = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, _teams, null!), mockPrivacy.Object);

        Assert.False(authServiceWithPrivacy.CanUserAccessChannel(publicGeneral, admin));
        Assert.False(authServiceWithPrivacy.CanUserAccessChannel(publicGeneral, regular));
    }

    [Fact]
    public void CanUserAccessChannel_AnnouncementPublicChannel_WhenAnnouncementOnly_ReturnsTrue()
    {
        var mockPrivacy = new Mock<IUserPrivacyService>();
        var admin = CreateEmployee("admin-user", isAdmin: true);
        var regular = CreateEmployee("regular-user", isAdmin: false);

        var announcementChannel = new ChatChannel
        {
            Id = "gen-announce",
            ChannelType = ChatChannelType.General,
            AllowedTeamIds = [],
            ParticipantIds = [],
            IsAnnouncementOnly = true
        };
        _channels.Save(announcementChannel);

        mockPrivacy.Setup(p => p.CanAccessPublicChannel(announcementChannel, It.IsAny<Employee>())).Returns(true);

        var authServiceWithPrivacy = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, _teams, null!), mockPrivacy.Object);

        Assert.True(authServiceWithPrivacy.CanUserAccessChannel(announcementChannel, admin));
        Assert.True(authServiceWithPrivacy.CanUserAccessChannel(announcementChannel, regular));
    }

    [Fact]
    public void CanUserPostToChannel_PublicGeneral_WhenAnnouncementOnly_ReturnsFalseForRegularUser_TrueForAdmin()
    {
        var mockPrivacy = new Mock<IUserPrivacyService>();
        var config = new PrivacyConfig { PublicChannels = PublicChannelPolicy.AnnouncementOnly };
        mockPrivacy.Setup(p => p.GetPrivacyConfig()).Returns(config);

        var authServiceWithPrivacy = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, _teams, null!), mockPrivacy.Object);

        var admin = CreateEmployee("admin-user", isAdmin: true);
        var regular = CreateEmployee("regular-user", isAdmin: false);

        var publicGeneral = new ChatChannel
        {
            Id = "gen-1",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true,
            AllowedTeamIds = [],
            ParticipantIds = [],
            IsAnnouncementOnly = false // even if entity is not explicitly marked, policy enforces announcement
        };
        _channels.Save(publicGeneral);

        Assert.True(authServiceWithPrivacy.CanUserPostToChannel(publicGeneral, admin));
        Assert.False(authServiceWithPrivacy.CanUserPostToChannel(publicGeneral, regular));
    }

    [Fact]
    public void GetChannelsForUser_WhenAnnouncementOnly_ReturnsOnlyAnnouncementPublicChannels()
    {
        var mockPrivacy = new Mock<IUserPrivacyService>();
        var regular = CreateEmployee("regular-user", isAdmin: false);
        _employees.Save(regular);

        var standardPublic = new ChatChannel
        {
            Id = "gen-standard",
            ChannelType = ChatChannelType.General,
            AllowedTeamIds = [],
            ParticipantIds = [],
            IsAnnouncementOnly = false
        };
        var announcementPublic = new ChatChannel
        {
            Id = "gen-announce",
            ChannelType = ChatChannelType.General,
            AllowedTeamIds = [],
            ParticipantIds = [],
            IsAnnouncementOnly = true
        };
        _channels.Save(standardPublic);
        _channels.Save(announcementPublic);

        mockPrivacy.Setup(p => p.CanAccessPublicChannel(standardPublic, regular)).Returns(false);
        mockPrivacy.Setup(p => p.CanAccessPublicChannel(announcementPublic, regular)).Returns(true);

        var authServiceWithPrivacy = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, _teams, null!), mockPrivacy.Object);

        var channels = authServiceWithPrivacy.GetChannelsForUser(regular.Id);
        Assert.DoesNotContain(channels, c => c.Id == "gen-standard");
        Assert.Contains(channels, c => c.Id == "gen-announce");
    }

    [Fact]
    public void GetChannelsForUser_WhenPublicDisabled_FiltersOutAllPublicChannels()
    {
        var mockPrivacy = new Mock<IUserPrivacyService>();
        var regular = CreateEmployee("regular-user", isAdmin: false);
        _employees.Save(regular);

        var publicGeneral = new ChatChannel
        {
            Id = "gen-public",
            ChannelType = ChatChannelType.General,
            IsDefaultGeneral = true,
            AllowedTeamIds = [],
            ParticipantIds = []
        };
        _channels.Save(publicGeneral);

        mockPrivacy.Setup(p => p.CanAccessPublicChannel(publicGeneral, regular)).Returns(false);

        var authServiceWithPrivacy = new ChatAuthorizationService(new CommunicationContext(_channels, null!, null!, null!, null!, null!), new HrContext(_employees, _teams, null!), mockPrivacy.Object);

        var channels = authServiceWithPrivacy.GetChannelsForUser(regular.Id);
        Assert.DoesNotContain(channels, c => c.Id == "gen-public");
    }

    #endregion

    #region CanUserManageChannel & CanUserDeleteChannel Tests

    [Fact]
    public void CanUserManageChannel_EncryptedChannel_LockedSession_ReturnsFalseEvenForAdmin()
    {
        var admin = CreateEmployee("admin-user", isAdmin: true);
        var encChannel = new ChatChannel
        {
            Id = "enc-1",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            CreatedById = admin.Id
        };
        _channels.Save(encChannel);

        // When session is locked, manage must be rejected
        var canManageLocked = _authService.CanUserManageChannel(encChannel, admin, isSessionUnlocked: false);
        Assert.False(canManageLocked);

        // When session is unlocked, admin/creator can manage
        var canManageUnlocked = _authService.CanUserManageChannel(encChannel, admin, isSessionUnlocked: true);
        Assert.True(canManageUnlocked);
    }

    [Fact]
    public void CanUserManageChannel_UnencryptedChannel_IgnoresSessionUnlockState()
    {
        var admin = CreateEmployee("admin-user-2", isAdmin: true);
        var regularChannel = new ChatChannel
        {
            Id = "reg-1",
            ChannelType = ChatChannelType.General,
            IsEncrypted = false,
            CreatedById = admin.Id
        };
        _channels.Save(regularChannel);

        Assert.True(_authService.CanUserManageChannel(regularChannel, admin, isSessionUnlocked: false));
        Assert.True(_authService.CanUserManageChannel(regularChannel, admin, isSessionUnlocked: true));
    }

    [Fact]
    public void CanUserDeleteChannel_EncryptedChannel_LockedSession_ReturnsFalseEvenForCreator()
    {
        var creator = CreateEmployee("creator-user", isAdmin: false);
        var encChannel = new ChatChannel
        {
            Id = "enc-delete-1",
            ChannelType = ChatChannelType.Group,
            IsEncrypted = true,
            CreatedById = creator.Id,
            ParticipantIds = new List<string> { creator.Id }
        };
        _channels.Save(encChannel);

        // When locked: rejected
        Assert.False(_authService.CanUserDeleteChannel(encChannel, creator, isSessionUnlocked: false));

        // When unlocked: allowed for creator
        Assert.True(_authService.CanUserDeleteChannel(encChannel, creator, isSessionUnlocked: true));
    }

    [Fact]
    public void CanUserDeleteChannel_EncryptedChannel_NonCreatorNonAdmin_ReturnsFalseEvenWhenUnlocked()
    {
        var creator = CreateEmployee("creator-user-2", isAdmin: false);
        var otherUser = CreateEmployee("other-user", isAdmin: false);
        var encChannel = new ChatChannel
        {
            Id = "enc-delete-2",
            ChannelType = ChatChannelType.Group,
            IsEncrypted = true,
            CreatedById = creator.Id,
            ParticipantIds = new List<string> { creator.Id, otherUser.Id }
        };
        _channels.Save(encChannel);

        Assert.False(_authService.CanUserDeleteChannel(encChannel, otherUser, isSessionUnlocked: true));
    }

    [Fact]
    public void CanUserManageAndDeleteChannel_DirectChannel_ReturnsFalseForEveryoneIncludingAdminAndCreator()
    {
        var creatorAdmin = CreateEmployee("dm-creator-admin", isAdmin: true);
        var otherParticipant = CreateEmployee("dm-peer", isAdmin: false);
        var dmChannel = new ChatChannel
        {
            Id = "dm-immutable-1",
            ChannelType = ChatChannelType.Direct,
            CreatedById = creatorAdmin.Id,
            ParticipantIds = new List<string> { creatorAdmin.Id, otherParticipant.Id }
        };
        _channels.Save(dmChannel);

        Assert.False(_authService.CanUserManageChannel(dmChannel, creatorAdmin));
        Assert.False(_authService.CanUserDeleteChannel(dmChannel, creatorAdmin));
        Assert.False(_authService.CanUserManageChannel(dmChannel, otherParticipant));
        Assert.False(_authService.CanUserDeleteChannel(dmChannel, otherParticipant));
    }

    [Fact]
    public void CanUserManageAndDeleteChannel_GroupChannel_AllowsOnlyCreatorOrParticipantAdmin()
    {
        var creator = CreateEmployee("grp-creator", isAdmin: false);
        var regularMemberWithPublicEdit = CreateEmployee(
            "grp-member-pub-edit",
            isAdmin: false,
            permissions: [AppPermissions.Chat.EditAllPublicChannels, AppPermissions.Chat.Use]);
        var participantAdmin = CreateEmployee("grp-admin-member", isAdmin: true);
        var nonParticipantAdmin = CreateEmployee("grp-admin-outsider", isAdmin: true);

        var groupChannel = new ChatChannel
        {
            Id = "grp-strict-1",
            ChannelType = ChatChannelType.Group,
            CreatedById = creator.Id,
            ParticipantIds = new List<string> { creator.Id, regularMemberWithPublicEdit.Id, participantAdmin.Id }
        };
        _channels.Save(groupChannel);

        Assert.True(_authService.CanUserManageChannel(groupChannel, creator));
        Assert.True(_authService.CanUserDeleteChannel(groupChannel, creator));

        Assert.True(_authService.CanUserManageChannel(groupChannel, participantAdmin));
        Assert.True(_authService.CanUserDeleteChannel(groupChannel, participantAdmin));

        // EditAllPublicChannels does NOT grant management rights over private Group channels
        Assert.False(_authService.CanUserManageChannel(groupChannel, regularMemberWithPublicEdit));
        Assert.False(_authService.CanUserDeleteChannel(groupChannel, regularMemberWithPublicEdit));

        // Non-participant Admin cannot manage or delete a private Group channel
        Assert.False(_authService.CanUserManageChannel(groupChannel, nonParticipantAdmin));
        Assert.False(_authService.CanUserDeleteChannel(groupChannel, nonParticipantAdmin));
    }

    [Fact]
    public void CanUserManageChannelEncryption_DirectChannel_AllowsAnyActiveParticipantAndRejectsOutsiders()
    {
        var creator = CreateEmployee("dm-enc-creator", isAdmin: false);
        var peer = CreateEmployee("dm-enc-peer", isAdmin: false);
        var outsiderAdmin = CreateEmployee("dm-enc-outsider-admin", isAdmin: true);
        var suspendedPeer = CreateEmployee("dm-enc-susp", isAdmin: false);
        suspendedPeer.IsSuspended = true;
        _employees.Save(suspendedPeer);

        var dmChannel = new ChatChannel
        {
            Id = "dm-enc-1",
            ChannelType = ChatChannelType.Direct,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id, peer.Id]
        };
        var legacyDmChannel = new ChatChannel
        {
            Id = "dm-enc-legacy",
            ChannelType = ChatChannelType.Direct,
            CreatedById = string.Empty,
            ParticipantIds = [creator.Id, peer.Id]
        };
        var suspendedDm = new ChatChannel
        {
            Id = "dm-enc-susp-ch",
            ChannelType = ChatChannelType.Direct,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id, suspendedPeer.Id]
        };

        Assert.True(_authService.CanUserManageChannelEncryption(dmChannel, creator));
        Assert.True(_authService.CanUserManageChannelEncryption(dmChannel, peer));
        Assert.False(_authService.CanUserManageChannelEncryption(dmChannel, outsiderAdmin));

        Assert.True(_authService.CanUserManageChannelEncryption(legacyDmChannel, creator));
        Assert.True(_authService.CanUserManageChannelEncryption(legacyDmChannel, peer));
        Assert.False(_authService.CanUserManageChannelEncryption(legacyDmChannel, outsiderAdmin));

        Assert.False(_authService.CanUserManageChannelEncryption(suspendedDm, suspendedPeer));
    }

    [Fact]
    public void CanUserManageChannelEncryption_NonDirectChannelsAndGuards_FollowsManagerAndStateRules()
    {
        var admin = CreateEmployee("enc-admin", isAdmin: true);
        var creator = CreateEmployee("enc-creator", isAdmin: false);
        var publicEditor = CreateEmployee("enc-pub-ed", isAdmin: false, permissions: [AppPermissions.Chat.Use, AppPermissions.Chat.EditAllPublicChannels]);
        var regularMember = CreateEmployee("enc-member", isAdmin: false);
        var noChatPerm = CreateEmployee("enc-noperm", isAdmin: false, permissions: []);
        var teamLeader = CreateEmployee("enc-team-leader", isAdmin: false);
        var teamMember = CreateEmployee("enc-team-member", teamId: "team-enc-1", isAdmin: false);

        _teams.Save(new Team { Id = "team-enc-1", Name = "Alpha", LeaderId = teamLeader.Id });

        var publicGeneral = new ChatChannel
        {
            Id = "gen-enc-pub",
            ChannelType = ChatChannelType.General,
            CreatedById = creator.Id
        };
        var restrictedGeneral = new ChatChannel
        {
            Id = "gen-enc-rest",
            ChannelType = ChatChannelType.General,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id, publicEditor.Id, regularMember.Id]
        };
        var teamChannel = new ChatChannel
        {
            Id = "team-enc-ch",
            ChannelType = ChatChannelType.Team,
            LinkedEntityId = "team-enc-1",
            AllowedTeamIds = ["team-enc-1"]
        };
        var groupChannel = new ChatChannel
        {
            Id = "grp-enc-ch",
            ChannelType = ChatChannelType.Group,
            CreatedById = creator.Id,
            ParticipantIds = [creator.Id, regularMember.Id, admin.Id]
        };
        var archivedChannel = new ChatChannel
        {
            Id = "arch-enc-ch",
            ChannelType = ChatChannelType.General,
            CreatedById = creator.Id,
            IsArchived = true
        };
        var lockedEncryptedChannel = new ChatChannel
        {
            Id = "locked-enc-ch",
            ChannelType = ChatChannelType.General,
            CreatedById = creator.Id,
            IsEncrypted = true
        };

        Assert.True(_authService.CanUserManageChannelEncryption(publicGeneral, admin));
        Assert.True(_authService.CanUserManageChannelEncryption(publicGeneral, creator));
        Assert.True(_authService.CanUserManageChannelEncryption(publicGeneral, publicEditor));
        Assert.False(_authService.CanUserManageChannelEncryption(publicGeneral, regularMember));
        Assert.False(_authService.CanUserManageChannelEncryption(publicGeneral, noChatPerm));

        Assert.True(_authService.CanUserManageChannelEncryption(restrictedGeneral, creator));
        Assert.False(_authService.CanUserManageChannelEncryption(restrictedGeneral, publicEditor));
        Assert.False(_authService.CanUserManageChannelEncryption(restrictedGeneral, regularMember));

        Assert.True(_authService.CanUserManageChannelEncryption(teamChannel, teamLeader));
        Assert.True(_authService.CanUserManageChannelEncryption(teamChannel, admin));
        Assert.False(_authService.CanUserManageChannelEncryption(teamChannel, teamMember));

        Assert.True(_authService.CanUserManageChannelEncryption(groupChannel, creator));
        Assert.True(_authService.CanUserManageChannelEncryption(groupChannel, admin));
        Assert.False(_authService.CanUserManageChannelEncryption(groupChannel, regularMember));

        Assert.False(_authService.CanUserManageChannelEncryption(archivedChannel, admin));
        Assert.False(_authService.CanUserManageChannelEncryption(lockedEncryptedChannel, admin, isSessionUnlocked: false));
        Assert.True(_authService.CanUserManageChannelEncryption(lockedEncryptedChannel, admin, isSessionUnlocked: true));
    }

    #endregion
}
