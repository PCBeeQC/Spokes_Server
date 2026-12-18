using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Tests.Core.Services.Identity;

public class AccountDeletionServiceTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly Mock<IConfiguration> _mockConfig;
    private readonly FileTokenService _fileTokenService;
    private readonly SessionService _sessionService;
    private readonly ExternalShareService _externalShareService;
    private readonly AccountDeletionService _service;
    private readonly List<string> _loggedOutSessionIds = [];

    public AccountDeletionServiceTests()
    {
        _mockConfig = new Mock<IConfiguration>();
        _mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        _mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(_mockConfig.Object);
        services.AddLogging(builder => builder.AddConsole());
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();

        _fileTokenService = new FileTokenService(
            _serviceProvider.GetRequiredService<IDataProtectionProvider>(),
            new MemoryCache(new MemoryCacheOptions()),
            _db.CoreContext.SystemConfigs);
        _sessionService = new SessionService(
            _db.CoreContext,
            _db.HrContext,
            fileTokenService: _fileTokenService);
        _sessionService.OnSessionRevoked += sessionId => _loggedOutSessionIds.Add(sessionId);
        _externalShareService = new ExternalShareService(
            _db.CoreContext,
            _db.HrContext,
            []);

        _service = CreateDeletionService(_sessionService);
    }

    private AccountDeletionService CreateDeletionService(
        SessionService sessionService,
        VoiceChannelService? voiceChannelService = null,
        IEnumerable<Spokes_Server.Core.Modules.IUserLifecycleHook>? lifecycleHooks = null) =>
        new(
            _db.HrContext,
            _db.CoreContext,
            _db.CommunicationContext,
            _mockConfig.Object,
            sessionService,
            new FileService(
                _mockConfig.Object,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FileService>.Instance,
                new CryptoService()),
            _fileTokenService,
            voiceChannelService ?? new Mock<VoiceChannelService>().Object,
            _externalShareService,
            lifecycleHooks);

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    #region 1. System Deleted User

    [Fact]
    public async Task DeleteAccount_WhenSystemDeletedUserDoesNotExist_CreatesSystemDeletedUser()
    {
        var emp = new Employee { Id = "emp-del-1", FirstName = "Alice", LastName = "Smith" };
        _db.Employees.Save(emp);

        Assert.Null(_db.Employees.GetById("system-deleted-user"));

        await _service.DeleteAccountAsync("emp-del-1");

        var sysUser = _db.Employees.GetById("system-deleted-user");
        Assert.NotNull(sysUser);
        Assert.Equal("system-deleted-user", sysUser.Id);
        Assert.Equal("Deleted", sysUser.FirstName);
        Assert.Equal("User", sysUser.LastName);
        Assert.Equal("deleted@system.local", sysUser.Email);
        Assert.False(sysUser.IsActive);
        Assert.True(sysUser.IsSystem);
        Assert.False(sysUser.IsSelectable);
    }

    [Fact]
    public async Task DeleteAccount_WhenSystemDeletedUserAlreadyExists_PreservesExistingUser()
    {
        var existingSysUser = new Employee
        {
            Id = "system-deleted-user",
            FirstName = "PreExisting",
            LastName = "SystemAccount",
            Email = "custom-sys@domain.com",
            IsActive = false
        };
        _db.Employees.Save(existingSysUser);

        var emp = new Employee { Id = "emp-del-2", FirstName = "Bob", LastName = "Jones" };
        _db.Employees.Save(emp);

        await _service.DeleteAccountAsync("emp-del-2");

        var sysUser = _db.Employees.GetById("system-deleted-user");
        Assert.NotNull(sysUser);
        Assert.Equal("PreExisting", sysUser.FirstName);
        Assert.Equal("SystemAccount", sysUser.LastName);
        Assert.Equal("custom-sys@domain.com", sysUser.Email);
        Assert.True(sysUser.IsSystem);
        Assert.False(sysUser.IsActive);
        Assert.False(sysUser.IsSelectable);
    }

    [Fact]
    public async Task DeleteAccount_CleansUpChannelParticipantsAndAllowedPostUsers()
    {
        var empId = "emp-channel-member";
        var otherId = "emp-channel-admin";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Channel", LastName = "User" });
        _db.Employees.Save(new Employee { Id = otherId, FirstName = "Admin", LastName = "User" });

        var channel = new ChatChannel
        {
            Id = "ch-test-cleanup",
            Name = "Announcement Channel",
            ParticipantIds = new List<string> { empId, otherId },
            AllowedPostUserIds = new List<string> { empId, otherId }
        };
        _db.ChatChannels.Save(channel);

        await _service.DeleteAccountAsync(empId);

        var reloadedChannel = _db.ChatChannels.GetById("ch-test-cleanup");
        Assert.NotNull(reloadedChannel);
        Assert.DoesNotContain(empId, reloadedChannel.ParticipantIds);
        Assert.Contains(otherId, reloadedChannel.ParticipantIds);
        Assert.DoesNotContain(empId, reloadedChannel.AllowedPostUserIds);
        Assert.Contains(otherId, reloadedChannel.AllowedPostUserIds);
    }

    #endregion

    #region 2. Device Sessions & Remote Logout

    [Fact]
    public async Task DeleteAccount_DeletesActiveSessions_AndTriggersRemoteLogout()
    {
        var empId = "emp-sessions";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "User", LastName = "Sessions" });

        var s1 = new DeviceSession { Id = "sess-1", EmployeeId = empId };
        var s2 = new DeviceSession { Id = "sess-2", EmployeeId = empId };
        var sOther = new DeviceSession { Id = "sess-other", EmployeeId = "emp-other" };

        _db.DeviceSessions.Save(s1);
        _db.DeviceSessions.Save(s2);
        _db.DeviceSessions.Save(sOther);

        await _service.DeleteAccountAsync(empId);

        Assert.Null(_db.DeviceSessions.GetById("sess-1"));
        Assert.Null(_db.DeviceSessions.GetById("sess-2"));
        Assert.NotNull(_db.DeviceSessions.GetById("sess-other"));

        Assert.Contains("sess-1", _loggedOutSessionIds);
        Assert.Contains("sess-2", _loggedOutSessionIds);
        Assert.DoesNotContain("sess-other", _loggedOutSessionIds);
    }

    [Fact]
    public async Task DeleteAccount_WithExcludeSessionId_AnonymizesAndRevokesExcludedSession_AndDeletesOthers()
    {
        var empId = "emp-exclude";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Exclude", LastName = "Tester" });

        var sCurrent = new DeviceSession { Id = "sess-current", EmployeeId = empId };
        var sOld = new DeviceSession { Id = "sess-old", EmployeeId = empId };

        _db.DeviceSessions.Save(sCurrent);
        _db.DeviceSessions.Save(sOld);

        var beforeTime = DateTime.UtcNow.AddSeconds(-1);
        await _service.DeleteAccountAsync(empId, excludeSessionId: "sess-current");
        var afterTime = DateTime.UtcNow.AddSeconds(1);

        // Excluded session should NOT be deleted; it should be re-parented and revoked
        var sCurrentUpdated = _db.DeviceSessions.GetById("sess-current");
        Assert.NotNull(sCurrentUpdated);
        Assert.Equal("system-deleted-user", sCurrentUpdated.EmployeeId);
        Assert.NotNull(sCurrentUpdated.RevokedAt);
        Assert.InRange(sCurrentUpdated.RevokedAt.Value, beforeTime, afterTime);

        // Other session for the same user should be deleted
        Assert.Null(_db.DeviceSessions.GetById("sess-old"));

        // Remote logout should only be triggered for the non-excluded session
        Assert.DoesNotContain("sess-current", _loggedOutSessionIds);
        Assert.Contains("sess-old", _loggedOutSessionIds);
    }

    [Fact]
    public void DeviceSession_ClearPushFields_ClearsAllPushRelatedProperties()
    {
        var session = new DeviceSession
        {
            Id = "sess-push-test",
            EmployeeId = "emp-push",
            PushEndpoint = "https://push.example.com/sub/123",
            PushP256dh = "p256dh-key-sample",
            PushAuth = "auth-secret-sample",
            PushPublicKey = "rsa-pub-sample",
            PushSubscriptionType = PushSubscriptionType.NativeRelay,
            PushEnabled = true,
            PushSubscribedAt = DateTime.UtcNow,
            PushUserAgent = "Mozilla/5.0 TestBrowser"
        };
        _db.DeviceSessions.Save(session);
        Assert.True(session.HasPush);

        _db.DeviceSessions.ClearPushFields(session);

        var updated = _db.DeviceSessions.GetById("sess-push-test");
        Assert.NotNull(updated);
        Assert.Null(updated.PushEndpoint);
        Assert.Equal(string.Empty, updated.PushP256dh);
        Assert.Equal(string.Empty, updated.PushAuth);
        Assert.Equal(string.Empty, updated.PushPublicKey);
        Assert.Equal(PushSubscriptionType.WebPush, updated.PushSubscriptionType);
        Assert.False(updated.PushEnabled);
        Assert.Null(updated.PushSubscribedAt);
        Assert.Equal(string.Empty, updated.PushUserAgent);
        Assert.False(updated.HasPush);
    }

    #endregion

    #region 3. Chat Messages & Attachments

    [Fact]
    public async Task DeleteAccount_ReparentsChatMessages_ClearsAttachments_DeletesAttachmentFiles_AndSetsDeletedText()
    {
        var empId = "emp-chat";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Chat", LastName = "User" });

        // Create attachment files on disk
        var attachDir = Path.Combine(_testDataPath, "attachments");
        Directory.CreateDirectory(attachDir);

        var file1Rel = Path.Combine("attachments", "photo1.png");
        var file2Rel = Path.Combine("attachments", "doc2.pdf");
        var file1Full = Path.Combine(_testDataPath, file1Rel);
        var file2Full = Path.Combine(_testDataPath, file2Rel);

        File.WriteAllText(file1Full, "dummy photo content");
        File.WriteAllText(file2Full, "dummy doc content");
        Assert.True(File.Exists(file1Full));
        Assert.True(File.Exists(file2Full));

        // Message 1: Empty text with attachment -> should become "[Deleted Image]"
        var msg1 = new ChatMessage
        {
            Id = "msg-1",
            SenderId = empId,
            Content = "   ",
            Attachments = new List<ChatAttachment>
            {
                new ChatAttachment { Id = "att-1", FilePath = file1Rel }
            }
        };

        // Message 2: Non-empty text with attachment -> text preserved, attachments cleared
        var msg2 = new ChatMessage
        {
            Id = "msg-2",
            SenderId = empId,
            Content = "Check out this document!",
            Attachments = new List<ChatAttachment>
            {
                new ChatAttachment { Id = "att-2", FilePath = file2Rel }
            }
        };

        // Message 3: Text only, no attachments -> text preserved, re-parented
        var msg3 = new ChatMessage
        {
            Id = "msg-3",
            SenderId = empId,
            Content = "Plain message without attachment",
            Attachments = new List<ChatAttachment>()
        };

        // Message 4: From another user -> untouched
        var msgOther = new ChatMessage
        {
            Id = "msg-other",
            SenderId = "emp-other",
            Content = "Hello from other user"
        };

        _db.ChatMessages.Save(msg1);
        _db.ChatMessages.Save(msg2);
        _db.ChatMessages.Save(msg3);
        _db.ChatMessages.Save(msgOther);

        await _service.DeleteAccountAsync(empId);

        // Physical attachment files should be deleted from disk
        Assert.False(File.Exists(file1Full));
        Assert.False(File.Exists(file2Full));

        // Message 1: re-parented, attachments wiped, empty content replaced with "[Deleted Image]"
        var updatedMsg1 = _db.ChatMessages.GetById("msg-1");
        Assert.NotNull(updatedMsg1);
        Assert.Equal("system-deleted-user", updatedMsg1.SenderId);
        Assert.Empty(updatedMsg1.Attachments);
        Assert.Equal("[Deleted Image]", updatedMsg1.Content);

        // Message 2: re-parented, attachments wiped, original content preserved
        var updatedMsg2 = _db.ChatMessages.GetById("msg-2");
        Assert.NotNull(updatedMsg2);
        Assert.Equal("system-deleted-user", updatedMsg2.SenderId);
        Assert.Empty(updatedMsg2.Attachments);
        Assert.Equal("Check out this document!", updatedMsg2.Content);

        // Message 3: re-parented, original content preserved
        var updatedMsg3 = _db.ChatMessages.GetById("msg-3");
        Assert.NotNull(updatedMsg3);
        Assert.Equal("system-deleted-user", updatedMsg3.SenderId);
        Assert.Equal("Plain message without attachment", updatedMsg3.Content);

        // Message 4: completely untouched
        var updatedOther = _db.ChatMessages.GetById("msg-other");
        Assert.NotNull(updatedOther);
        Assert.Equal("emp-other", updatedOther.SenderId);
        Assert.Equal("Hello from other user", updatedOther.Content);
    }

    [Fact]
    public async Task DeleteAccount_WhenAttachmentFileDoesNotExistOnDisk_CleansUpWithoutThrowing()
    {
        var empId = "emp-missing-file";
        _db.Employees.Save(new Employee { Id = empId });

        var msg = new ChatMessage
        {
            Id = "msg-missing-file",
            SenderId = empId,
            Content = null!,
            Attachments = new List<ChatAttachment>
            {
                new ChatAttachment { Id = "att-missing", FilePath = "attachments/non-existent-file.bin" }
            }
        };
        _db.ChatMessages.Save(msg);

        await _service.DeleteAccountAsync(empId);

        var updated = _db.ChatMessages.GetById("msg-missing-file");
        Assert.NotNull(updated);
        Assert.Equal("system-deleted-user", updated.SenderId);
        Assert.Empty(updated.Attachments);
        Assert.Equal("[Deleted Image]", updated.Content);
    }

    [Fact]
    public async Task DeleteAccount_AnonymizesOldMessagesNotCurrentlyInCache()
    {
        var empId = "emp-old-chat";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Old", LastName = "User" });

        var channelDir = Path.Combine(_testDataPath, "chat", "ch-archive", "messages");
        Directory.CreateDirectory(channelDir);

        var attachRel = Path.Combine("attachments", "old-photo.jpg");
        var attachFull = Path.Combine(_testDataPath, attachRel);
        Directory.CreateDirectory(Path.GetDirectoryName(attachFull)!);
        File.WriteAllText(attachFull, "binary-content");

        var oldMsg = new ChatMessage
        {
            Id = "msg-old-uncached",
            ChannelId = "ch-archive",
            SenderId = empId,
            Content = "",
            SentAt = DateTime.UtcNow.AddDays(-30),
            Attachments = new List<ChatAttachment>
            {
                new ChatAttachment { Id = "att-old", FilePath = attachRel }
            }
        };

        File.WriteAllText(Path.Combine(channelDir, "msg-old-uncached.json"), System.Text.Json.JsonSerializer.Serialize(oldMsg));

        // Load repository from disk: it will index the message, but will not cache it because SentAt > 7 days ago
        _db.ChatMessages.LoadFromDisk();

        // Verify it is not in the in-memory cache
        Assert.DoesNotContain(_db.ChatMessages.GetByChannel("ch-archive"), m => m.Id == "msg-old-uncached");

        // Act
        await _service.DeleteAccountAsync(empId);

        // Assert: The message was found and anonymized
        var reloaded = _db.ChatMessages.GetById("msg-old-uncached");
        Assert.NotNull(reloaded);
        Assert.Equal("system-deleted-user", reloaded.SenderId);
        Assert.Empty(reloaded.Attachments);
        Assert.Equal("[Deleted Image]", reloaded.Content);
        Assert.False(File.Exists(attachFull));
    }

    #endregion

    #region 4. Shared Data Re-parenting (ReportedMessages) & Module Lifecycle Hooks

    [Fact]
    public async Task DeleteAccount_ReparentsReportedMessages_ToSystemDeletedUser()
    {
        var empId = "emp-reporter";
        _db.Employees.Save(new Employee { Id = empId });

        var report1 = new ReportedMessage { Id = "rep-1", ReporterId = empId, ReportedUserId = "bad-actor" };
        var report2 = new ReportedMessage { Id = "rep-2", ReporterId = "other-reporter", ReportedUserId = "bad-actor" };

        _db.ReportedMessages.Save(report1);
        _db.ReportedMessages.Save(report2);

        await _service.DeleteAccountAsync(empId);

        var updated1 = _db.ReportedMessages.GetById("rep-1");
        Assert.NotNull(updated1);
        Assert.Equal("system-deleted-user", updated1.ReporterId);

        var updated2 = _db.ReportedMessages.GetById("rep-2");
        Assert.NotNull(updated2);
        Assert.Equal("other-reporter", updated2.ReporterId);
    }

    [Fact]
    public async Task DeleteAccount_InvokesRegisteredUserLifecycleHooks_AndContinuesOnHookFailure()
    {
        var empId = "emp-hooks";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Hook", LastName = "Target", IsActive = true });

        var invokedIds = new List<string>();
        var failingHook = new Mock<Spokes_Server.Core.Modules.IUserLifecycleHook>();
        failingHook.SetupGet(h => h.ModuleId).Returns("FailingModule");
        failingHook.Setup(h => h.OnUserDeletingAsync(It.IsAny<Employee>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated hook failure"));

        var succeedingHook = new Mock<Spokes_Server.Core.Modules.IUserLifecycleHook>();
        succeedingHook.SetupGet(h => h.ModuleId).Returns("HealthyModule");
        succeedingHook.Setup(h => h.OnUserDeletingAsync(It.IsAny<Employee>(), It.IsAny<CancellationToken>()))
            .Callback<Employee, CancellationToken>((emp, _) => invokedIds.Add(emp.Id))
            .Returns(Task.CompletedTask);

        var serviceWithHooks = CreateDeletionService(_sessionService, lifecycleHooks: [failingHook.Object, succeedingHook.Object]);

        await serviceWithHooks.DeleteAccountAsync(empId);

        Assert.Single(invokedIds);
        Assert.Equal(empId, invokedIds[0]);
        Assert.Null(_db.Employees.GetById(empId));
    }

    #endregion

    #region 6. User Records & Linked OpenId Accounts

    [Fact]
    public async Task DeleteAccount_DeletesLinkedOpenIdAccounts_AndEmployeeRecord()
    {
        var empId = "emp-oid";
        var otherId = "emp-oid-other";

        _db.Employees.Save(new Employee { Id = empId, FirstName = "Oid", LastName = "User" });
        _db.Employees.Save(new Employee { Id = otherId, FirstName = "Oid", LastName = "Keep" });

        var acc1 = new OpenIdAccount { Id = "oid-1", LinkedEmployeeId = empId, Sub = "sub-1" };
        var acc2 = new OpenIdAccount { Id = "oid-2", LinkedEmployeeId = empId, Sub = "sub-2" };
        var accKeep = new OpenIdAccount { Id = "oid-keep", LinkedEmployeeId = otherId, Sub = "sub-keep" };

        _db.OpenIdAccounts.Save(acc1);
        _db.OpenIdAccounts.Save(acc2);
        _db.OpenIdAccounts.Save(accKeep);

        await _service.DeleteAccountAsync(empId);

        // OpenID accounts for empId deleted
        Assert.Null(_db.OpenIdAccounts.GetById("oid-1"));
        Assert.Null(_db.OpenIdAccounts.GetById("oid-2"));
        // OpenID accounts for other user preserved
        Assert.NotNull(_db.OpenIdAccounts.GetById("oid-keep"));

        // Employee record deleted
        Assert.Null(_db.Employees.GetById(empId));
        Assert.NotNull(_db.Employees.GetById(otherId));
    }

    #endregion

    #region 7. Physical Directory Wipe

    [Fact]
    public async Task DeleteAccount_DeletesPhysicalEmployeeDirectory()
    {
        var empId = "emp-disk";
        var otherId = "emp-disk-keep";

        _db.Employees.Save(new Employee { Id = empId });
        _db.Employees.Save(new Employee { Id = otherId });

        var empDir = Path.Combine(_testDataPath, "Employees", empId);
        var subDir = Path.Combine(empDir, "Avatar");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "avatar.png"), "avatar data");

        var otherDir = Path.Combine(_testDataPath, "Employees", otherId);
        Directory.CreateDirectory(otherDir);
        File.WriteAllText(Path.Combine(otherDir, "file.txt"), "other data");

        Assert.True(Directory.Exists(empDir));
        Assert.True(Directory.Exists(otherDir));

        await _service.DeleteAccountAsync(empId);

        Assert.False(Directory.Exists(empDir));
        Assert.True(Directory.Exists(otherDir));
    }

    [Fact]
    public async Task DeleteAccount_WhenEmployeeDirectoryDoesNotExist_CompletesSuccessfully()
    {
        var empId = "emp-no-dir";
        _db.Employees.Save(new Employee { Id = empId });

        var empDir = Path.Combine(_testDataPath, "Employees", empId);
        Assert.False(Directory.Exists(empDir));

        await _service.DeleteAccountAsync(empId);

        Assert.Null(_db.Employees.GetById(empId));
    }

    #endregion

    #region End-to-End Integration

    [Fact]
    public async Task DeleteAccount_FullAccountDeletion_CleansAllUserAssetsAndPreservesOthers()
    {
        var empId = "emp-full-test";
        var otherId = "emp-untouched";

        _db.Employees.Save(new Employee { Id = empId, FirstName = "Full", LastName = "Deletion" });
        _db.Employees.Save(new Employee { Id = otherId, FirstName = "Untouched", LastName = "User" });

        // Sessions
        var sCurrent = new DeviceSession { Id = "s-cur", EmployeeId = empId };
        var sOtherSess = new DeviceSession { Id = "s-oth", EmployeeId = empId };
        var sUntouched = new DeviceSession { Id = "s-unt", EmployeeId = otherId };
        _db.DeviceSessions.Save(sCurrent);
        _db.DeviceSessions.Save(sOtherSess);
        _db.DeviceSessions.Save(sUntouched);

        // Chat with attachment
        var attachDir = Path.Combine(_testDataPath, "attachments");
        Directory.CreateDirectory(attachDir);
        var attachRel = Path.Combine("attachments", "full_test.png");
        var attachFull = Path.Combine(_testDataPath, attachRel);
        File.WriteAllText(attachFull, "image payload");

        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "m-full",
            SenderId = empId,
            Content = "",
            Attachments = new List<ChatAttachment> { new ChatAttachment { FilePath = attachRel } }
        });

        // Reported Messages
        _db.ReportedMessages.Save(new ReportedMessage { Id = "r-full", ReporterId = empId, ReportedUserId = "other" });

        // Linked OpenID
        _db.OpenIdAccounts.Save(new OpenIdAccount { Id = "oid-full", LinkedEmployeeId = empId, Sub = "sub-full" });

        // Employee Directory
        var empDir = Path.Combine(_testDataPath, "Employees", empId);
        Directory.CreateDirectory(empDir);
        File.WriteAllText(Path.Combine(empDir, "data.bin"), "some bytes");

        // Act: Delete account while keeping s-cur as the excluded session
        await _service.DeleteAccountAsync(empId, excludeSessionId: "s-cur");

        // Verify System Deleted User created
        var sysUser = _db.Employees.GetById("system-deleted-user");
        Assert.NotNull(sysUser);

        // Verify Employee deleted
        Assert.Null(_db.Employees.GetById(empId));
        Assert.NotNull(_db.Employees.GetById(otherId));

        // Verify Sessions
        var curSess = _db.DeviceSessions.GetById("s-cur");
        Assert.NotNull(curSess);
        Assert.Equal("system-deleted-user", curSess.EmployeeId);
        Assert.NotNull(curSess.RevokedAt);
        Assert.Null(_db.DeviceSessions.GetById("s-oth"));
        Assert.NotNull(_db.DeviceSessions.GetById("s-unt"));

        // Verify Chat
        var chatMsg = _db.ChatMessages.GetById("m-full");
        Assert.NotNull(chatMsg);
        Assert.Equal("system-deleted-user", chatMsg.SenderId);
        Assert.Equal("[Deleted Image]", chatMsg.Content);
        Assert.Empty(chatMsg.Attachments);
        Assert.False(File.Exists(attachFull));

        // Verify Reports
        Assert.Equal("system-deleted-user", _db.ReportedMessages.GetById("r-full")!.ReporterId);

        // Verify OpenId
        Assert.Null(_db.OpenIdAccounts.GetById("oid-full"));

        // Verify Physical Directory
        Assert.False(Directory.Exists(empDir));
    }

    [Fact]
    public async Task DeleteAccount_WhenAttachmentPathInvalidOrLocked_ContinuesAndCompletesAnonymization()
    {
        var empId = "emp-locked-file";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "FileFail", LastName = "User" });

        // Add chat message with attachment path pointing to a nonexistent/illegal path
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "m-fail",
            SenderId = empId,
            Content = "Test",
            Attachments = new List<ChatAttachment> { new ChatAttachment { FilePath = "invalid\0path/file.bin" } }
        });

        // Act - should not throw
        await _service.DeleteAccountAsync(empId);

        // Verify account deletion and anonymization completed
        Assert.Null(_db.Employees.GetById(empId));
        var msg = _db.ChatMessages.GetById("m-fail");
        Assert.NotNull(msg);
        Assert.Equal("system-deleted-user", msg.SenderId);
    }

    [Fact]
    public async Task DeleteAccount_WhenTargetIsSoleActiveAdmin_ThrowsAndPreservesAccount()
    {
        var soleAdmin = new Employee { Id = "emp-sole-admin", FirstName = "Sole", LastName = "Admin", IsActive = true, IsAdmin = true };
        var regular = new Employee { Id = "emp-reg-stay", FirstName = "Regular", LastName = "User", IsActive = true, IsAdmin = false };
        _db.Employees.Save(soleAdmin);
        _db.Employees.Save(regular);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.DeleteAccountAsync(soleAdmin.Id));
        Assert.NotNull(_db.Employees.GetById(soleAdmin.Id));

        // Promoting a second active admin permits deleting the first admin
        var secondAdmin = new Employee { Id = "emp-second-admin", FirstName = "Second", LastName = "Admin", IsActive = true, IsAdmin = true };
        _db.Employees.Save(secondAdmin);

        await _service.DeleteAccountAsync(soleAdmin.Id);
        Assert.Null(_db.Employees.GetById(soleAdmin.Id));
        Assert.NotNull(_db.Employees.GetById(secondAdmin.Id));
    }

    [Fact]
    public async Task DeleteAccountAsync_EvictsVoiceEndsSlideshowsAndScrubsCalendarAvatarsReactionsAndKeys()
    {
        var empId = "emp-full-wipe";
        var otherId = "emp-other-cal";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Wipe", LastName = "User", IsActive = true });
        _db.Employees.Save(new Employee { Id = otherId, FirstName = "Keep", LastName = "User", IsActive = true, IsAdmin = true });

        var avatarDir = Path.Combine(_testDataPath, "Uploads", "avatars", empId);
        var sigDir = Path.Combine(_testDataPath, "Uploads", "signatures", empId);
        Directory.CreateDirectory(avatarDir);
        Directory.CreateDirectory(sigDir);
        File.WriteAllText(Path.Combine(avatarDir, "avatar.png"), "png");
        File.WriteAllText(Path.Combine(sigDir, "sig.png"), "png");

        _db.CalendarEvents.Save(new CalendarEvent { Id = "evt-own-del", EmployeeId = empId, Title = "Private Owned" });
        var sharedEvt = new CalendarEvent { Id = "evt-shared-del", EmployeeId = otherId, Title = "Shared", Attendees = [otherId, empId] };
        sharedEvt.UserReminderPreferences[empId] = new CalendarUserReminderPreference { IsMuted = true };
        _db.CalendarEvents.Save(sharedEvt);

        var chan = new ChatChannel { Id = "ch-wipe", ParticipantIds = [empId, otherId] };
        chan.EncryptedEpochKeys[1] = new Dictionary<string, string> { [empId] = "enc-key", [otherId] = "keep-key" };
        _db.ChatChannels.Save(chan);

        var otherMsg = new ChatMessage
        {
            Id = "msg-react-wipe",
            ChannelId = chan.Id,
            SenderId = otherId,
            Reactions = [$"👍:{empId}", $"👍:{otherId}"],
            ReadBy = [empId, otherId]
        };
        _db.ChatMessages.Save(otherMsg);

        var voiceSvcMock = new Mock<Spokes_Server.Core.Services.Communication.Voice.VoiceChannelService>();
        voiceSvcMock.Setup(v => v.EvictUserFromAllVoiceChannelsAsync(empId, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var shareLink = new ExternalShareLink
        {
            Id = "link-del-1",
            ResourceType = ExternalShareCapabilities.ResourceTypeMeeting,
            ResourceId = "mtg-del-1",
            CreatedByEmployeeId = empId,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
        };
        _db.CoreContext.ExternalShareLinks.Save(shareLink);
        var guestSession = new ExternalGuestSession
        {
            Id = "gsess-del-1",
            ShareLinkId = shareLink.Id,
            DisplayName = "Guest User",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
        };
        _db.CoreContext.ExternalGuestSessions.Save(guestSession);

        var slideshowSvc = new SlideshowSessionService();
        var slideSess = slideshowSvc.CreateDirectSession(empId, "conn-del", "alb-1");
        var sessionWithSlideshow = new SessionService(
            _db.CoreContext,
            _db.HrContext,
            fileTokenService: _fileTokenService,
            slideshowSessions: slideshowSvc);

        var fullService = CreateDeletionService(sessionWithSlideshow, voiceChannelService: voiceSvcMock.Object);

        await fullService.DeleteAccountAsync(empId);

        voiceSvcMock.Verify(v => v.EvictUserFromAllVoiceChannelsAsync(empId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(_db.CoreContext.ExternalShareLinks.GetById(shareLink.Id)!.RevokedAtUtc);
        Assert.NotNull(_db.CoreContext.ExternalGuestSessions.GetById(guestSession.Id)!.RevokedAtUtc);
        Assert.Null(slideshowSvc.GetSessionById(slideSess.SessionId));
        Assert.Null(_db.CalendarEvents.GetById("evt-own-del"));
        Assert.DoesNotContain(empId, _db.CalendarEvents.GetById("evt-shared-del")!.Attendees);
        Assert.False(_db.CalendarEvents.GetById("evt-shared-del")!.UserReminderPreferences.ContainsKey(empId));
        Assert.False(Directory.Exists(avatarDir));
        Assert.False(Directory.Exists(sigDir));
        Assert.False(_db.ChatChannels.GetById(chan.Id)!.EncryptedEpochKeys[1].ContainsKey(empId));
        Assert.Equal([$"👍:{otherId}"], _db.ChatMessages.GetById(otherMsg.Id)!.Reactions);
        Assert.Equal([otherId], _db.ChatMessages.GetById(otherMsg.Id)!.ReadBy);

        // Deleted user avatar context must fail closed even for an admin
        var avatarProvider = new Spokes_Server.Core.Services.Storage.AvatarFileAccessProvider(_db.Employees);
        Assert.False(avatarProvider.CanAccess(_db.Employees.GetById(otherId)!, empId));
    }

    [Fact]
    public async Task DeleteAccountAsync_PurgesArrivalCheckInsReadStatesSiloRequestsPollKeysAndIndexSenderId()
    {
        var empId = "emp-wave4-del";
        var otherId = "emp-wave4-stay";
        _db.Employees.Save(new Employee { Id = empId, FirstName = "Delete", LastName = "Me", IsActive = true });
        _db.Employees.Save(new Employee { Id = otherId, FirstName = "Keep", LastName = "Me", IsActive = true, IsAdmin = true });

        var silo = new Silo { Id = "silo-del", Name = "TempSilo", MemberIds = [empId, otherId], ManagerIds = [empId] };
        _db.CoreContext.Silos.Save(silo);
        _db.CoreContext.SiloJoinRequests.Save(new SiloJoinRequest { Id = "sjr-1", EmployeeId = empId, SiloId = silo.Id });
        _db.CoreContext.SiloCreationRequests.Save(new SiloCreationRequest { Id = "scr-1", RequesterEmployeeId = empId, RequestedName = "Req" });
        _db.CommunicationContext.ArrivalCheckIns.Save(new ArrivalCheckIn { Id = "arr-1", SenderId = empId, ChannelId = "ch-1", PlaceLabel = "Home" });
        _db.ChatReadStates.MarkAsRead(empId, "ch-1");

        var poll = new ChatPoll
        {
            Id = "poll-del-1",
            ChannelId = "ch-1",
            CreatorId = otherId,
            EncryptedPollKeys = new Dictionary<string, string> { [empId] = "secret-key", [otherId] = "keep-key" }
        };
        _db.CommunicationContext.ChatPolls.Save(poll);

        _db.ChatMessages.Save(new ChatMessage { Id = "msg-idx-del", ChannelId = "ch-1", SenderId = empId, Content = "hello" });

        await _service.DeleteAccountAsync(empId);

        Assert.DoesNotContain(empId, _db.CoreContext.Silos.GetById(silo.Id)!.MemberIds);
        Assert.DoesNotContain(empId, _db.CoreContext.Silos.GetById(silo.Id)!.ManagerIds);
        Assert.Null(_db.CoreContext.SiloJoinRequests.GetById("sjr-1"));
        Assert.Null(_db.CoreContext.SiloCreationRequests.GetById("scr-1"));
        Assert.Null(_db.CommunicationContext.ArrivalCheckIns.GetById("arr-1"));
        Assert.Null(_db.ChatReadStates.GetReadState(empId, "ch-1"));
        Assert.False(_db.CommunicationContext.ChatPolls.GetById("poll-del-1")!.EncryptedPollKeys.ContainsKey(empId));

        var indexEntries = _db.ChatMessages.GetIndexForChannel("ch-1");
        var idxEntry = Assert.Single(indexEntries, e => e.Id == "msg-idx-del");
        Assert.Equal(AccountDeletionService.SystemDeletedUserId, idxEntry.SenderId);
    }

    #endregion
}

