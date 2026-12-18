using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Services;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Tests.Core.Services.Storage;

public class FileAccessProvidersTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;

    private readonly TeamRepository _teams;
    private readonly ChatChannelRepository _channels;
    private readonly AlbumRepository _albums;

    public FileAccessProvidersTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_FileAccess_" + Guid.NewGuid().ToString());
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } };
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

            _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

            _teams = new TeamRepository(_persistence, _config);


            _channels = new ChatChannelRepository(_persistence, _config);
            _albums = new AlbumRepository(_persistence, _config);
        }

        public void Dispose()
        {
            _persistence.Dispose();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}"); }
            }
        }

        #region AvatarFileAccessProvider Tests

        [Fact]
        public void AvatarFileAccessProvider_CanAccessAsync_ReturnsTrue()
        {
            var provider = new AvatarFileAccessProvider();
            var user = new Employee { Id = "user-1", IsAdmin = false };

            var result = provider.CanAccess(user, "any-context-id");
            Assert.True(result);
        }

        [Theory]
        [InlineData("bot-abc123")]
        [InlineData("webhook-def456")]
        public void AvatarFileAccessProvider_CanAccess_AllowsIntegrationAvatarsForReadableUsersAndDeniesBanned(string contextId)
        {
            var employees = new EmployeeRepository(_persistence, _config);
            var provider = new AvatarFileAccessProvider(employees);
            var activeUser = new Employee { Id = "u-active", IsActive = true, IsBanned = false };
            var bannedUser = new Employee { Id = "u-banned", IsActive = true, IsBanned = true };

            Assert.True(provider.CanAccess(activeUser, contextId));
            Assert.False(provider.CanAccess(bannedUser, contextId));
        }

        #endregion







        #region ChatFileAccessProvider Tests

        [Fact]
        public void ChatFileAccessProvider_ReturnsTrueForAdmin_WhenChannelInAccessibleList()
        {
            var chatAuthMock = new Mock<IChatAuthorizationService>();
            chatAuthMock.Setup(s => s.CanUserAccessChannel("admin-accessible-channel", "admin")).Returns(true);

            var provider = new ChatFileAccessProvider(chatAuthMock.Object);
            var admin = new Employee { Id = "admin", IsAdmin = true };

            var result = provider.CanAccess(admin, "admin-accessible-channel");
            Assert.True(result);
        }

        [Fact]
        public void ChatFileAccessProvider_ReturnsFalseForAdmin_WhenChannelNotInAccessibleList()
        {
            var chatAuthMock = new Mock<IChatAuthorizationService>();
            chatAuthMock.Setup(s => s.CanUserAccessChannel("private-dm-channel", "admin")).Returns(false);

            var provider = new ChatFileAccessProvider(chatAuthMock.Object);
            var admin = new Employee { Id = "admin", IsAdmin = true };

            var result = provider.CanAccess(admin, "private-dm-channel");
            Assert.False(result);
        }

        [Fact]
        public void ChatFileAccessProvider_ReturnsTrueForParticipants()
        {
            var employees = new EmployeeRepository(_persistence, _config);
            var chatAuth = new ChatAuthorizationService(new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!), new Spokes_Server.Aggregate.Contexts.HrContext(employees, _teams, null!));

            var provider = new ChatFileAccessProvider(chatAuth, _channels);
            var user = new Employee { Id = "user-1", Permissions = [AppPermissions.Chat.Use] };
            var channel = new ChatChannel { Id = "c1", ParticipantIds = new List<string> { "user-1" }, ChannelType = ChatChannelType.Direct };
            _channels.Save(channel);

            var result = provider.CanAccess(user, "c1");
            Assert.True(result);
        }

        [Fact]
        public void ChatFileAccessProvider_ReturnsTrueForGeneralChannel()
        {
            var employees = new EmployeeRepository(_persistence, _config);
            var chatAuth = new ChatAuthorizationService(new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!), new Spokes_Server.Aggregate.Contexts.HrContext(employees, _teams, null!));

            var provider = new ChatFileAccessProvider(chatAuth, _channels);
            var user = new Employee { Id = "user-stranger", Permissions = [AppPermissions.Chat.Use] };
            var channel = new ChatChannel { Id = "c2", ChannelType = ChatChannelType.General };
            _channels.Save(channel);

            var result = provider.CanAccess(user, "c2");
            Assert.True(result);
        }

        [Fact]
        public void ChatFileAccessProvider_ReturnsFalseForUserNotInChannel()
        {
            var chatAuthMock = new Mock<IChatAuthorizationService>();
            chatAuthMock.Setup(s => s.CanUserAccessChannel("target-channel", "user-1")).Returns(false);

            var provider = new ChatFileAccessProvider(chatAuthMock.Object);
            var user = new Employee { Id = "user-1", IsAdmin = false };

            var result = provider.CanAccess(user, "target-channel");
            Assert.False(result);
        }

        #endregion

        #region AlbumFileAccessProvider Tests

        [Fact]
        public void AlbumFileAccessProvider_ReturnsTrueForChannelMembersAndFalseForNonMembers()
        {
            var mockChatAuth = new Mock<IChatAuthorizationService>();
            mockChatAuth.Setup(s => s.CanUserAccessChannel("chan-shared", "user-in-channel")).Returns(true);
            mockChatAuth.Setup(s => s.CanUserAccessChannel("other-chan", "other-user")).Returns(true);

            var provider = new AlbumFileAccessProvider(_albums, mockChatAuth.Object);

            var album = new Album
            {
                Id = "album-1",
                OwnerId = "user-owner",
                ContributorUserIds = new List<string> { "user-contrib" },
                SharedWithChannelIds = new List<string> { "chan-shared" }
            };
            _albums.Save(album);

            // Owner access
            Assert.True(provider.CanAccess(new Employee { Id = "user-owner", Permissions = [AppPermissions.Albums.View] }, "album-1"));

            // Contributor access
            Assert.True(provider.CanAccess(new Employee { Id = "user-contrib", Permissions = [AppPermissions.Albums.View] }, "album-1"));

            // Channel member access (O(1) direct auth check without scanning all employees)
            Assert.True(provider.CanAccess(new Employee { Id = "user-in-channel", Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use] }, "album-1"));

            // Non-member access denied
            Assert.False(provider.CanAccess(new Employee { Id = "user-outsider", Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use] }, "album-1"));
        }

        [Fact]
        public void AlbumFileAccessProvider_ReturnsFalseWhenAlbumDoesNotExist()
        {
            var mockChatAuth = new Mock<IChatAuthorizationService>();
            var provider = new AlbumFileAccessProvider(_albums, mockChatAuth.Object);
            var user = new Employee { Id = "user-1", IsAdmin = false };

            var result = provider.CanAccess(user, "non-existent-album");
            Assert.False(result);
        }

        [Fact]
        public void AlbumFileAccessProvider_CanUpload_ReturnsTrueForOwnerAndContributor_FalseForChannelMembersAndOutsiders()
        {
            var mockChatAuth = new Mock<IChatAuthorizationService>();
            mockChatAuth.Setup(s => s.CanUserAccessChannel("chan-shared", "user-in-channel")).Returns(true);

            var provider = new AlbumFileAccessProvider(_albums, mockChatAuth.Object);

            var album = new Album
            {
                Id = "album-upload-test",
                OwnerId = "user-owner",
                ContributorUserIds = new List<string> { "user-contrib" },
                SharedWithChannelIds = new List<string> { "chan-shared" }
            };
            _albums.Save(album);

            // Owner can upload
            Assert.True(provider.CanUpload(new Employee { Id = "user-owner", Permissions = [AppPermissions.Albums.View] }, "album-upload-test"));

            // Contributor can upload
            Assert.True(provider.CanUpload(new Employee { Id = "user-contrib", Permissions = [AppPermissions.Albums.View] }, "album-upload-test"));

            // Channel member CANNOT upload (read-only access)
            Assert.False(provider.CanUpload(new Employee { Id = "user-in-channel", Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use] }, "album-upload-test"));

            // Outsider CANNOT upload
            Assert.False(provider.CanUpload(new Employee { Id = "user-outsider", Permissions = [AppPermissions.Albums.View, AppPermissions.Chat.Use] }, "album-upload-test"));

            // Non-existent album
            Assert.False(provider.CanUpload(new Employee { Id = "user-owner", Permissions = [AppPermissions.Albums.View] }, "non-existent-album"));
        }

        #endregion

        #region TempFileAccessProvider Tests

        [Fact]
        public void TempFileAccessProvider_CanAccess_AlwaysReturnsFalse()
        {
            var provider = new TempFileAccessProvider();
            var admin = new Employee { Id = "admin1", IsAdmin = true, IsActive = true, IsSuspended = false, IsBanned = false };
            var employee = new Employee
            {
                Id = "emp1",
                IsActive = true,
                Permissions = new List<string> { AppPermissions.Admin.ManageSettings }
            };

            Assert.False(provider.CanAccess(admin, Guid.NewGuid().ToString()));
            Assert.False(provider.CanAccess(employee, Guid.NewGuid().ToString()));
            Assert.False(provider.CanAccess(null!, Guid.NewGuid().ToString()));
        }

        [Theory]
        [InlineData(AppPermissions.Admin.ManageSettings)]
        public void TempFileAccessProvider_CanUpload_ReturnsTrueForAuthorizedPermission(string permission)
        {
            var provider = new TempFileAccessProvider();
            var employee = new Employee
            {
                Id = "emp1",
                IsActive = true,
                IsSuspended = false,
                IsBanned = false,
                Permissions = new List<string> { permission }
            };

            Assert.True(provider.CanUpload(employee, "ctx-1"));
        }

        [Fact]
        public void TempFileAccessProvider_CanUpload_HonorsTempUploadPermissionContributors()
        {
            var contributor = new Mock<ITempUploadPermissionContributor>();
            contributor.Setup(c => c.GetAllowedTempUploadPermissions()).Returns(["Module.CustomUpload"]);
            var provider = new TempFileAccessProvider([contributor.Object]);

            var allowed = new Employee { Id = "emp1", IsActive = true, Permissions = ["Module.CustomUpload"] };
            var denied = new Employee { Id = "emp2", IsActive = true, Permissions = [AppPermissions.Chat.Use] };

            Assert.True(provider.CanUpload(allowed, "ctx-1"));
            Assert.False(provider.CanUpload(denied, "ctx-1"));
        }

        [Fact]
        public void TempFileAccessProvider_CanUpload_ReturnsTrueForAdmin_AndFalseWithoutEligiblePermission()
        {
            var provider = new TempFileAccessProvider();
            var admin = new Employee { Id = "admin1", IsAdmin = true, IsActive = true };
            var unprivileged = new Employee { Id = "emp1", IsActive = true, Permissions = new List<string> { AppPermissions.Chat.Use } };

            Assert.True(provider.CanUpload(admin, "ctx-1"));
            Assert.False(provider.CanUpload(unprivileged, "ctx-1"));
            Assert.False(provider.CanUpload(null!, "ctx-1"));
        }

        [Theory]
        [InlineData(false, false, false)] // Inactive
        [InlineData(true, true, false)]   // Suspended
        [InlineData(true, false, true)]   // Banned
        public void TempFileAccessProvider_CanUpload_ReturnsFalseForInactiveSuspendedOrBannedEmployee(bool isActive, bool isSuspended, bool isBanned)
        {
            var provider = new TempFileAccessProvider();
            var employee = new Employee
            {
                Id = "emp1",
                IsAdmin = true,
                IsActive = isActive,
                IsSuspended = isSuspended,
                IsBanned = isBanned
            };

            Assert.False(provider.CanAccess(employee, Guid.NewGuid().ToString()));
            Assert.False(provider.CanUpload(employee, Guid.NewGuid().ToString()));
        }

        #endregion


        #region Status Guard & Read/Upload Separation Tests Across Providers

        [Theory]
        [InlineData(false, false, false)] // Inactive
        [InlineData(true, false, true)]   // Banned
        public void AllProviders_DenyInactiveOrBannedUsersForBothReadAndUpload(bool isActive, bool isSuspended, bool isBanned)
        {
            _albums.Save(new Album { Id = "alb-status", OwnerId = "u1" });
            _channels.Save(new ChatChannel { Id = "chan-status", ChannelType = ChatChannelType.General });

            var chatAuth = new ChatAuthorizationService(
                new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!),
                new Spokes_Server.Aggregate.Contexts.HrContext(new EmployeeRepository(_persistence, _config), _teams, null!));

            var user = new Employee { Id = "u1", IsAdmin = true, IsActive = isActive, IsSuspended = isSuspended, IsBanned = isBanned };

            var avatar = new AvatarFileAccessProvider();
            var album = new AlbumFileAccessProvider(_albums, chatAuth, _channels);
            var chat = new ChatFileAccessProvider(chatAuth, _channels);

            Assert.False(avatar.CanAccess(user, "u1"));
            Assert.False(avatar.CanUpload(user, "u1"));
            Assert.False(album.CanAccess(user, "alb-status"));
            Assert.False(album.CanUpload(user, "alb-status"));
            Assert.False(chat.CanAccess(user, "chan-status"));
            Assert.False(chat.CanUpload(user, "chan-status"));
        }

        [Fact]
        public void AllReadableProviders_AllowSuspendedUserForRead_AndDenySuspendedUserForUpload()
        {
            _albums.Save(new Album { Id = "alb-susp", OwnerId = "u_susp" });
            _channels.Save(new ChatChannel { Id = "chan-susp", ChannelType = ChatChannelType.General });

            var chatAuth = new ChatAuthorizationService(
                new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!),
                new Spokes_Server.Aggregate.Contexts.HrContext(new EmployeeRepository(_persistence, _config), _teams, null!));

            var suspendedUser = new Employee
            {
                Id = "u_susp",
                IsActive = true,
                IsSuspended = true,
                IsBanned = false,
                Permissions = new List<string>
                {
                    AppPermissions.Albums.View,
                    AppPermissions.Chat.Use
                }
            };

            var avatar = new AvatarFileAccessProvider();
            var album = new AlbumFileAccessProvider(_albums, chatAuth, _channels);
            var chat = new ChatFileAccessProvider(chatAuth, _channels);

            Assert.True(avatar.CanAccess(suspendedUser, "u_susp"));
            Assert.False(avatar.CanUpload(suspendedUser, "u_susp"));

            Assert.True(album.CanAccess(suspendedUser, "alb-susp"));
            Assert.False(album.CanUpload(suspendedUser, "alb-susp"));

            Assert.True(chat.CanAccess(suspendedUser, "chan-susp"));
            Assert.False(chat.CanUpload(suspendedUser, "chan-susp"));
        }

        [Fact]
        public void ChatFileAccessProvider_CanUpload_EnforcesChannelPostPermissionAndBlocksArchivedOrAnnouncementReadOnly()
        {
            var normalChannel = new ChatChannel { Id = "c-normal", ChannelType = ChatChannelType.General };
            var archivedChannel = new ChatChannel { Id = "c-archived", ChannelType = ChatChannelType.General, IsArchived = true };
            var announceChannel = new ChatChannel
            {
                Id = "c-announce",
                ChannelType = ChatChannelType.General,
                IsAnnouncementOnly = true,
                AllowedPostUserIds = new List<string> { "u-poster" }
            };
            _channels.Save(normalChannel);
            _channels.Save(archivedChannel);
            _channels.Save(announceChannel);

            var chatAuth = new ChatAuthorizationService(
                new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!),
                new Spokes_Server.Aggregate.Contexts.HrContext(new EmployeeRepository(_persistence, _config), _teams, null!));
            var provider = new ChatFileAccessProvider(chatAuth, _channels);
            var regularMember = new Employee { Id = "u-reader", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
            var allowedPoster = new Employee { Id = "u-poster", IsActive = true, Permissions = [AppPermissions.Chat.Use] };

            Assert.True(provider.CanUpload(regularMember, "c-normal"));
            Assert.False(provider.CanUpload(regularMember, "c-archived"));
            Assert.False(provider.CanUpload(regularMember, "c-announce"));
            Assert.True(provider.CanUpload(allowedPoster, "c-announce"));
        }

        [Fact]
        public void AvatarFileAccessProvider_CanUpload_EnforcesWriteAuthorization()
        {
            var avatar = new AvatarFileAccessProvider();
            var user = new Employee { Id = "u1", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
            var admin = new Employee { Id = "admin1", IsActive = true, IsAdmin = true };

            Assert.True(avatar.CanUpload(user, "u1"));
            Assert.False(avatar.CanUpload(user, "u2"));
            Assert.True(avatar.CanUpload(admin, "u2"));
        }

        #endregion
    }


