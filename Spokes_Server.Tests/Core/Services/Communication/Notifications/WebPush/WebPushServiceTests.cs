using Moq;
using Moq.Protected;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using System.Net.Http;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.IO;
using System;
using Xunit;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Constants;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Exceptions;

namespace Spokes_Server.Tests.Core.Services.Communication.Notifications.WebPush;

public class WebPushServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;

    // Repos
    private readonly DeviceSessionRepository _sessions;
    private readonly EmployeeRepository _employees;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly ServerConfigRepository _serverConfigs;

    // Services
    private readonly VoiceStateService _voiceState;
    private readonly PresenceStateService _presenceState;
    private readonly NotificationQueueService _notificationQueue;
    private readonly LicenseValidationService _licenseValidation;

    // Mocks
    private readonly Mock<ILogger<WebPushService>> _mockLogger;
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
    private readonly Mock<IDataProtectionProvider> _mockDataProtection;
    private readonly Mock<IDataProtector> _mockProtector;
    private readonly Mock<Spokes_Server.Core.Services.Logging.ISystemLogService> _mockSystemLog;
    private readonly Mock<HttpMessageHandler> _mockHttpMessageHandler;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<HttpContent, string> _capturedRequestBodies = new();

    // SUT
    private readonly WebPushService _sut;

    public WebPushServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_WebPush_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDataDir);

        var configDict = new Dictionary<string, string?> { ["DataPath"] = _testDataDir , ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"};
        _config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();

        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        
        _sessions = new DeviceSessionRepository(_persistence, _config);
        _employees = new EmployeeRepository(_persistence, _config);
        _companyProfile = new CompanyProfileRepository(_persistence, _config);
        _systemConfigs = new SystemConfigRepository(_persistence, _config);
        _serverConfigs = new ServerConfigRepository(_persistence, _config);

        _voiceState = new VoiceStateService();
        _presenceState = new PresenceStateService(_voiceState);
        _notificationQueue = new NotificationQueueService(new Mock<ILogger<NotificationQueueService>>().Object, _persistence, _config, _companyProfile);

        _licenseValidation = new LicenseValidationService(new Mock<ILogger<LicenseValidationService>>().Object, SpokesConstants.LicensePublicKeyPem);

        _mockLogger = new Mock<ILogger<WebPushService>>();
        _mockHttpClientFactory = new Mock<IHttpClientFactory>();
        _mockDataProtection = new Mock<IDataProtectionProvider>();
        _mockProtector = new Mock<IDataProtector>();
        _mockSystemLog = new Mock<Spokes_Server.Core.Services.Logging.ISystemLogService>();

        _mockDataProtection.Setup(p => p.CreateProtector(It.IsAny<string>())).Returns(_mockProtector.Object);
        _mockProtector.Setup(p => p.Protect(It.IsAny<byte[]>())).Returns([1, 2, 3, 4]);

        _mockHttpMessageHandler = new Mock<HttpMessageHandler>();
        _mockHttpMessageHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) =>
            {
                if (req.Content != null)
                {
                    _capturedRequestBodies[req.Content] = ReadContentStream(req.Content);
                }
            })
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK));
        var httpClient = new HttpClient(_mockHttpMessageHandler.Object);
        _mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

            var coreContext = new CoreContext(_companyProfile, null!, _serverConfigs, _systemConfigs, _sessions, null!);
            var hrContext = new HrContext(_employees, null!, null!);

            _sut = new WebPushService(
                coreContext,
                hrContext,
                _presenceState,
                _notificationQueue,
                _mockLogger.Object,
                _mockHttpClientFactory.Object,
                _mockSystemLog.Object,
                _licenseValidation,
                dataProtection: _mockDataProtection.Object);
        }

        public void Dispose()
        {
            _persistence.Dispose();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup error: {ex.Message}"); }
            }
        }

        private void SetupValidVapidConfig()
        {
            var (pub, priv) = WebPushService.GenerateVapidKeys();

            var profile = new CompanyProfile
            {
                Id = "1",
                VapidPublicKey = pub,
                VapidPrivateKey = priv,
                VapidSubject = "mailto:test@example.com",
                LicensePayload = null // Use demo mode
            };
            _companyProfile.Save(profile);
            
            string currentDemoVer = $"server-v{DateTime.UtcNow.Year}.{DateTime.UtcNow.Month}.1";
            var serverConfig = new ServerConfig 
            { 
                Id = "Global",
                DatabaseCreationVersion = currentDemoVer
            };
            _serverConfigs.Save(serverConfig);
        }

        private static void SetExpiredRelayTrialTicket(ServerConfig config)
        {
            using var escrow = System.Security.Cryptography.RSA.Create(2048);
            config.ServerMasterRsaPublicKey = escrow.ToXmlString(false);
            config.RelayTrialTicket = new RelayTrialTicket
            {
                Fingerprint = RelayTrialTicketService.ComputeFingerprint(config.ServerMasterRsaPublicKey)!,
                IssuedAt = DateTime.UtcNow.AddMonths(-3).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ExpiresAt = DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Signature = "relay-signature"
            };
        }

        [Fact]
        public void GetVapidPublicKey_WhenNotConfigured_ReturnsEmptyString()
        {
            var key = _sut.GetVapidPublicKey();
            Assert.Equal(string.Empty, key);
        }

        [Fact]
        public void GetVapidPublicKey_WhenConfigured_ReturnsPublicKey()
        {
            SetupValidVapidConfig();
            var key = _sut.GetVapidPublicKey();
            Assert.NotEmpty(key);
        }

        [Fact]
        public void IsConfigured_WhenNoKeys_ReturnsFalse()
        {
            Assert.False(_sut.IsConfigured);
        }

        [Fact]
        public void IsConfigured_WhenBothKeys_ReturnsTrue()
        {
            SetupValidVapidConfig();
            Assert.True(_sut.IsConfigured);
        }

        [Fact]
        public async Task SendNotificationAsync_WhenUserNotificationsDisabled_SkipsSend()
        {
            SetupValidVapidConfig();
            _employees.Save(new Employee { Id = "user1", PushNotificationsEnabled = false });
            await _sut.SendNotificationAsync(new PushNotificationRequest { UserId = "user1", Title = "Test", Body = "Body" });
            Assert.Empty(_notificationQueue.DequeueAll("user1"));
        }

        [Fact]
        public async Task SendNotificationAsync_WhenOutsideSchedule_QueuesNotification()
        {
            SetupValidVapidConfig();
            
            var emp = new Employee 
            { 
                Id = "user1", 
                PushNotificationsEnabled = true,
                NotificationScheduleEnabled = true,
                NotificationSchedule = [new DaySchedule { Day = DateTime.Now.DayOfWeek, IsEnabled = false }]
            };
            _employees.Save(emp);

            await _sut.SendNotificationAsync(new PushNotificationRequest { UserId = "user1", Title = "Test", Body = "Body" });
            
            var queued = _notificationQueue.DequeueAll("user1");
            Assert.Single(queued);
            Assert.Equal("Test", queued[0].Title);
        }

        [Fact]
        public async Task SendNotificationAsync_WhenWithinSchedule_SendsPush()
        {
            SetupValidVapidConfig();
            
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);
            
            _sessions.Save(new DeviceSession 
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            await _sut.SendNotificationAsync(new PushNotificationRequest { UserId = "user1", Title = "Test", Body = "Body" });

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Post),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendClearNotificationAsync_WhenValid_SendsSilentPush()
        {
            SetupValidVapidConfig();
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);
            
            _sessions.Save(new DeviceSession 
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay,
                DeviceType = DeviceType.Mobile
            });

            await _sut.SendClearNotificationAsync("user1", "thread1");

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Post),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendNotificationDirectAsync_WhenValid_SendsPush()
        {
            SetupValidVapidConfig();
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);
            
            _sessions.Save(new DeviceSession 
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            await _sut.SendNotificationDirectAsync(new PushNotificationRequest { UserId = "user1", Title = "Test Direct", Body = "Body" });

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Post),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendDeviceTestNotificationAsync_WhenNotConfigured_ThrowsDomainException()
        {
            var ex = await Assert.ThrowsAsync<DomainException>(() => 
                _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "sub1", UserId = "user1", Title = "Test", Body = "Body" }));
            Assert.Equal("VAPID_NOT_CONFIGURED", ex.ErrorCode);
        }

        [Fact]
        public async Task SendDeviceTestNotificationAsync_WhenSubscriptionNotFound_ThrowsDomainException()
        {
            SetupValidVapidConfig();
            var ex = await Assert.ThrowsAsync<DomainException>(() => 
                _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "sub1", UserId = "user1", Title = "Test", Body = "Body" }));
            Assert.Equal("SUBSCRIPTION_NOT_FOUND", ex.ErrorCode);
        }

        [Fact]
        public async Task SendDeviceTestNotificationAsync_WhenValid_SendsPush()
        {
            SetupValidVapidConfig();
            
            _sessions.Save(new DeviceSession 
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            var result = await _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "sub1", UserId = "user1", Title = "Test", Body = "Body" });
            Assert.True(result.IsSuccess);
            Assert.False(result.IsPayloadEncrypted);

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Post),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendDeviceTestNotificationAsync_WhenNativePushHasPublicKey_ReturnsEncryptedTrue()
        {
            SetupValidVapidConfig();
            
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var publicKeyBase64 = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());

            _sessions.Save(new DeviceSession 
            {
                Id = "sub_enc",
                EmployeeId = "user_enc",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay,
                PushPublicKey = publicKeyBase64
            });

            var result = await _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "sub_enc", UserId = "user_enc", Title = "Test", Body = "Body" });
            Assert.True(result.IsSuccess);
            Assert.True(result.IsPayloadEncrypted);
        }

        [Fact]
        public async Task SendDeviceTestNotificationAsync_WhenUserHasCustomSound_SendsPushWithCustomSound()
        {
            SetupValidVapidConfig();
            
            var emp = new Employee
            {
                Id = "user_custom_sound",
                FirstName = "Test",
                LastName = "User"
            };
            emp.SetNotificationSound("chat", "mixkit_happy_bell_alert_601");
            _employees.Save(emp);

            _sessions.Save(new DeviceSession 
            {
                Id = "sub_custom",
                EmployeeId = "user_custom_sound",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            await _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "sub_custom", UserId = "user_custom_sound", Title = "Test", Body = "Body" });

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req => 
                    req.Method == HttpMethod.Post && 
                    ContentContains(req.Content, "mixkit_happy_bell_alert_601.wav")),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendNotificationDirectAsync_WhenIsSilentTrue_OmitsSoundInRelayPayload()
        {
            SetupValidVapidConfig();
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);

            _sessions.Save(new DeviceSession
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            await _sut.SendNotificationDirectAsync(new PushNotificationRequest { UserId = "user1", Title = "Test Silent", Body = "Body", IsSilent = true });

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Post &&
                    ContentContains(req.Content, "\"isSilent\":true", StringComparison.OrdinalIgnoreCase) &&
                    ContentContains(req.Content, "\"sound\":null", StringComparison.OrdinalIgnoreCase)),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendNotificationDirectAsync_WhenWebPushSubscription_CreatesClientFromHttpClientFactory()
        {
            SetupValidVapidConfig();
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);

            _sessions.Save(new DeviceSession
            {
                Id = "sub_webpush",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.WebPush,
                PushP256dh = "BM123",
                PushAuth = "auth123"
            });

            await _sut.SendNotificationDirectAsync(new PushNotificationRequest { UserId = "user1", Title = "Test Pooled", Body = "Body" });

            _mockHttpClientFactory.Verify(f => f.CreateClient(It.IsAny<string>()), Times.AtLeastOnce());
        }

        [Fact]
        public async Task TestPushAsync_ClearsPushFields_OnHttp410Gone()
        {
            SetupValidVapidConfig();
            var session = new DeviceSession 
            { 
                Id = "s1_410", 
                EmployeeId = "u1_410", 
                PushEnabled = true, 
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            };
            _sessions.Save(session);
            _employees.Save(new Employee { Id = "u1_410", PushNotificationsEnabled = true });

            _mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Gone));

            var exception = await Assert.ThrowsAsync<DomainException>(() => _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "s1_410", UserId = "u1_410", Title = "test title", Body = "test body" }));
            Assert.Equal("PUSH_TOKEN_EXPIRED", exception.ErrorCode);
            Assert.Contains("has expired or the app was uninstalled", exception.Message);

            var updatedSession = _sessions.GetById("s1_410");
            Assert.Null(updatedSession.PushEndpoint);
            Assert.False(updatedSession.PushEnabled);
        }

        [Fact]
        public async Task TestPushAsync_ThrowsLicenseExpired_WhenTrialExpired()
        {
            var session = new DeviceSession 
            { 
                Id = "s2_expired", 
                EmployeeId = "u2_expired", 
                PushEnabled = true, 
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            };
            _sessions.Save(session);
            _employees.Save(new Employee { Id = "u2_expired", PushNotificationsEnabled = true });
            var (pub, priv) = WebPushService.GenerateVapidKeys();
            _companyProfile.Save(new CompanyProfile { VapidSubject = "mailto:test@test.com", VapidPublicKey = pub, VapidPrivateKey = priv });

            // Expired 6 months ago
            var expiredVersion = $"{DateTime.UtcNow.AddMonths(-6).Year}.{DateTime.UtcNow.AddMonths(-6).Month}.1";
            var globalCfg = _serverConfigs.GetOrCreateGlobalConfig();
            globalCfg.DatabaseCreationVersion = expiredVersion;
            SetExpiredRelayTrialTicket(globalCfg);
            _serverConfigs.Save(globalCfg);

            var licenseValidation = new LicenseValidationService(
                new Mock<ILogger<LicenseValidationService>>().Object);

            var coreContext = new CoreContext(_companyProfile, null!, _serverConfigs, _systemConfigs, _sessions, null!);
            var hrContext = new HrContext(_employees, null!, null!);

            var sut = new WebPushService(
                coreContext,
                hrContext,
                _presenceState,
                _notificationQueue,
                _mockLogger.Object,
                _mockHttpClientFactory.Object,
                _mockSystemLog.Object,
                licenseValidation,
                dataProtection: _mockDataProtection.Object);

            var exception = await Assert.ThrowsAsync<LicenseExpiredException>(() => sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest { SubscriptionId = "s2_expired", UserId = "u2_expired", Title = "test title", Body = "test body" }));
            Assert.Equal("TRIAL_EXPIRED", exception.ErrorCode);
            Assert.Contains("Cannot send test notification: Your 2-month free trial", exception.Message);
        }

        [Fact]
        public async Task SendNotificationAsync_SkipsRelayPush_WhenTrialExpired()
        {
            var session = new DeviceSession 
            { 
                Id = "s3_expired", 
                EmployeeId = "u3_expired", 
                PushEnabled = true, 
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            };
            _sessions.Save(session);
            _employees.Save(new Employee { Id = "u3_expired", PushNotificationsEnabled = true });

            var expiredVersion = $"{DateTime.UtcNow.AddMonths(-6).Year}.{DateTime.UtcNow.AddMonths(-6).Month}.1";
            var globalCfg = _serverConfigs.GetOrCreateGlobalConfig();
            globalCfg.DatabaseCreationVersion = expiredVersion;
            SetExpiredRelayTrialTicket(globalCfg);
            _serverConfigs.Save(globalCfg);

            var licenseValidation = new LicenseValidationService(
                new Mock<ILogger<LicenseValidationService>>().Object);

            var mockHttpFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);

            var coreContext = new CoreContext(_companyProfile, null!, _serverConfigs, _systemConfigs, _sessions, null!);
            var hrContext = new HrContext(_employees, null!, null!);

            var sut = new WebPushService(
                coreContext,
                hrContext,
                _presenceState,
                _notificationQueue,
                _mockLogger.Object,
                mockHttpFactory.Object,
                _mockSystemLog.Object,
                licenseValidation,
                dataProtection: _mockDataProtection.Object);

            // Because license is expired, CreateClient must NOT be called on mockHttpFactory (strict mock will throw if called)
            await sut.SendNotificationAsync(new PushNotificationRequest { UserId = "u3_expired", Title = "title", Body = "body" });
        }

        [Fact]
        public void IsNativePushAllowed_ReturnsExpectedStatus()
        {
            // Without a relay trial ticket the trial has not started yet: the server must try the relay.
            Assert.True(_sut.IsNativePushAllowed());
            var statusBefore = _sut.GetNativePushStatus();
            Assert.True(statusBefore.IsAvailable);
            Assert.Equal("Valid", statusBefore.Status);

            // Once the relay's ticket has expired, native push is blocked locally.
            var globalCfg = _serverConfigs.GetOrCreateGlobalConfig();
            SetExpiredRelayTrialTicket(globalCfg);
            _serverConfigs.Save(globalCfg);

            Assert.False(_sut.IsNativePushAllowed());
            var statusAfter = _sut.GetNativePushStatus();
            Assert.False(statusAfter.IsAvailable);
            Assert.Equal("Expired", statusAfter.Status);
        }

        [Fact]
        public void GenerateVapidKeys_ReturnsValidP256Keys()
        {
            var (publicKey, privateKey) = WebPushService.GenerateVapidKeys();

            Assert.False(string.IsNullOrWhiteSpace(publicKey));
            Assert.False(string.IsNullOrWhiteSpace(privateKey));

            var pubBytes = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(publicKey);
            var privBytes = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(privateKey);

            // Uncompressed P-256 public key is 65 bytes starting with 0x04
            Assert.Equal(65, pubBytes.Length);
            Assert.Equal(0x04, pubBytes[0]);

            // P-256 private key scalar is 32 bytes
            Assert.Equal(32, privBytes.Length);
        }

        private string GetContentString(HttpContent? content)
        {
            if (content == null) return string.Empty;
            if (_capturedRequestBodies.TryGetValue(content, out var captured))
            {
                return captured;
            }
            return ReadContentStream(content);
        }

        private static string ReadContentStream(HttpContent content)
        {
            try
            {
                var stream = content.ReadAsStream();
                if (stream.CanSeek)
                {
                    stream.Position = 0;
                }
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                var text = reader.ReadToEnd();
                if (stream.CanSeek)
                {
                    stream.Position = 0;
                }
                return text;
            }
            catch (NotSupportedException)
            {
                return content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
        }

        private bool ContentContains(HttpContent? content, string text)
        {
            return ContentContains(content, text, StringComparison.Ordinal);
        }

        private bool ContentContains(HttpContent? content, string text, StringComparison comparison)
        {
            var body = GetContentString(content);
            return body.Contains(text, comparison);
        }

        private static string DecryptRelayInnerPayload(string outerJson, System.Security.Cryptography.RSA rsa)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(outerJson);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("isEncrypted").GetBoolean());
            var encryptedKey = Convert.FromBase64String(root.GetProperty("encryptedKey").GetString()!);
            var nonce = Convert.FromBase64String(root.GetProperty("nonce").GetString()!);
            var ciphertext = Convert.FromBase64String(root.GetProperty("ciphertext").GetString()!);
            var tag = Convert.FromBase64String(root.GetProperty("tag").GetString()!);

            var aesKey = rsa.Decrypt(encryptedKey, System.Security.Cryptography.RSAEncryptionPadding.OaepSHA1);
            var plaintextBytes = new byte[ciphertext.Length];
            using var aesGcm = new System.Security.Cryptography.AesGcm(aesKey, 16);
            aesGcm.Decrypt(nonce, ciphertext, tag, plaintextBytes);
            return System.Text.Encoding.UTF8.GetString(plaintextBytes);
        }

        [Fact]
        public async Task SendNotificationAsync_EncryptedMessage_WhenDeviceLacksVaultCookie_SendsMaskedPayload()
        {
            SetupValidVapidConfig();
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);

            _sessions.Save(new DeviceSession
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay,
                PushPublicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()),
                HasVaultCookie = false
            });

            string? sentOuterJson = null;
            _mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => sentOuterJson = GetContentString(req.Content))
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

            var request = new PushNotificationRequest
            {
                UserId = "user1",
                Title = "Alice",
                Body = "Decrypted Secret Plaintext",
                IsEncrypted = true,
                MaskedBody = "🔒 New Secure Message"
            };

            await _sut.SendNotificationAsync(request);

            Assert.NotNull(sentOuterJson);
            Assert.DoesNotContain("Decrypted Secret Plaintext", sentOuterJson);
            var innerJson = DecryptRelayInnerPayload(sentOuterJson!, rsa);
            Assert.Contains("New Secure Message", innerJson);
            Assert.DoesNotContain("Decrypted Secret Plaintext", innerJson);
        }

        [Fact]
        public async Task SendNotificationAsync_EncryptedMessage_WhenDeviceHasVaultCookie_SendsDecryptedPayload()
        {
            SetupValidVapidConfig();
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var emp = new Employee { Id = "user1", PushNotificationsEnabled = true };
            _employees.Save(emp);

            _sessions.Save(new DeviceSession
            {
                Id = "sub1",
                EmployeeId = "user1",
                PushEnabled = true,
                PushEndpoint = "https://example.com/push",
                PushSubscriptionType = PushSubscriptionType.NativeRelay,
                PushPublicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()),
                HasVaultCookie = true
            });

            string? sentOuterJson = null;
            _mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => sentOuterJson = GetContentString(req.Content))
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

            var request = new PushNotificationRequest
            {
                UserId = "user1",
                Title = "Alice",
                Body = "Decrypted Secret Plaintext",
                IsEncrypted = true,
                MaskedBody = "🔒 New Secure Message"
            };

            await _sut.SendNotificationAsync(request);

            Assert.NotNull(sentOuterJson);
            Assert.DoesNotContain("Decrypted Secret Plaintext", sentOuterJson);
            var innerJson = DecryptRelayInnerPayload(sentOuterJson!, rsa);
            Assert.Contains("Decrypted Secret Plaintext", innerJson);
        }

        [Theory]
        [InlineData(true, false, "Decrypted Plaintext", "🔒 New Secure Message", "🔒 New Secure Message")]
        [InlineData(true, true, "Decrypted Plaintext", "🔒 New Secure Message", "Decrypted Plaintext")]
        [InlineData(false, false, "Regular Message", null, "Regular Message")]
        [InlineData(false, true, "Regular Message", null, "Regular Message")]
        public void PushNotificationRequest_GetEffectiveBodyForDevice_ReturnsExpectedBody(
            bool isEncrypted, bool hasVaultCookie, string body, string? maskedBody, string expected)
        {
            var request = new PushNotificationRequest
            {
                UserId = "u1",
                Title = "Test",
                Body = body,
                IsEncrypted = isEncrypted,
                MaskedBody = maskedBody
            };

            var result = request.GetEffectiveBodyForDevice(hasVaultCookie);
            Assert.Equal(expected, result);
        }

        [Fact]
        public async Task SendNotificationAsync_WhenExcludedSessionIdsProvided_SkipsExcludedSessionAndDeliversToOtherDevices()
        {
            SetupValidVapidConfig();
            _employees.Save(new Employee { Id = "user-multi-phone", PushNotificationsEnabled = true });

            _sessions.Save(new DeviceSession
            {
                Id = "sess-android-focused",
                EmployeeId = "user-multi-phone",
                DeviceType = DeviceType.Mobile,
                PushEnabled = true,
                PushEndpoint = "fcm-token-android",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            _sessions.Save(new DeviceSession
            {
                Id = "sess-iphone-background",
                EmployeeId = "user-multi-phone",
                DeviceType = DeviceType.Mobile,
                PushEnabled = true,
                PushEndpoint = "apns-token-iphone",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            var request = new PushNotificationRequest
            {
                UserId = "user-multi-phone",
                Title = "Alice",
                Body = "Alice started a voice call",
                Category = "call",
                Tier = PresenceTier.All,
                ExcludedSessionIds = new[] { "sess-android-focused" }
            };

            await _sut.SendNotificationAsync(request);

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Post &&
                    ContentContains(req.Content, "apns-token-iphone", StringComparison.OrdinalIgnoreCase) &&
                    !ContentContains(req.Content, "fcm-token-android", StringComparison.OrdinalIgnoreCase)),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendNotificationAsync_WhenUserInVoiceCall_SilencesMobilePushPayload()
        {
            SetupValidVapidConfig();
            var emp = new Employee { Id = "user-voice", PushNotificationsEnabled = true };
            _employees.Save(emp);

            _sessions.Save(new DeviceSession
            {
                Id = "sub-mobile",
                EmployeeId = "user-voice",
                DeviceType = DeviceType.Mobile,
                PushEnabled = true,
                PushEndpoint = "https://example.com/push-mobile",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            _voiceState.NotifyVoiceMemberJoined("vc-1", "user-voice");

            var request = new PushNotificationRequest
            {
                UserId = "user-voice",
                Title = "Bob",
                Body = "Hello during call",
                Category = "chat",
                Sound = "spokesnotif1.wav",
                IsSilent = false
            };

            await _sut.SendNotificationAsync(request);

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Once(),
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Post &&
                    ContentContains(req.Content, "\"isSilent\":true") &&
                    ContentContains(req.Content, "\"sound\":null")),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task SendClearNotificationAsync_DispatchesToBothMobileAndDesktopNativeRelay_WhileSkippingWebPush()
        {
            SetupValidVapidConfig();
            _employees.Save(new Employee { Id = "user-clear-all", PushNotificationsEnabled = true });

            _sessions.Save(new DeviceSession
            {
                Id = "sub-mobile-relay",
                EmployeeId = "user-clear-all",
                DeviceType = DeviceType.Mobile,
                PushEnabled = true,
                PushEndpoint = "fcm-mobile-token",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            _sessions.Save(new DeviceSession
            {
                Id = "sub-desktop-relay",
                EmployeeId = "user-clear-all",
                DeviceType = DeviceType.Desktop,
                PushEnabled = true,
                PushEndpoint = "fcm-desktop-token",
                PushSubscriptionType = PushSubscriptionType.NativeRelay
            });

            _sessions.Save(new DeviceSession
            {
                Id = "sub-browser-webpush",
                EmployeeId = "user-clear-all",
                DeviceType = DeviceType.Desktop,
                PushEnabled = true,
                PushEndpoint = "https://example.com/webpush",
                PushSubscriptionType = PushSubscriptionType.WebPush,
                PushP256dh = "BM123",
                PushAuth = "auth123"
            });

            await _sut.SendClearNotificationAsync("user-clear-all", "chan-42");

            // Both Mobile AND Desktop NativeRelay sessions receive clear_notification; browser WebPush is skipped
            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Exactly(2),
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Post &&
                    ContentContains(req.Content, "\"category\":\"clear_notification\"", StringComparison.OrdinalIgnoreCase) &&
                    ContentContains(req.Content, "\"threadId\":\"chan-42\"", StringComparison.OrdinalIgnoreCase)),
                ItExpr.IsAny<CancellationToken>()
            );
        }

        [Fact]
        public async Task UnifiedPush_DeliversDirectlyWithoutLicense_SupportsClearAndTest_AndCleansUpOn410Gone()
        {
            SetupValidVapidConfig();
            var (clientP256dh, _) = WebPushService.GenerateVapidKeys();
            var clientAuth = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(new byte[16]);

            // Force expired license to verify UnifiedPush bypasses Spokes_PushRelay license gating completely
            var globalCfg = _serverConfigs.GetOrCreateGlobalConfig();
            SetExpiredRelayTrialTicket(globalCfg);
            _serverConfigs.Save(globalCfg);

            _employees.Save(new Employee { Id = "user-up-1", PushNotificationsEnabled = true });
            var upSession = new DeviceSession
            {
                Id = "sub-up-1",
                EmployeeId = "user-up-1",
                DeviceType = DeviceType.Mobile,
                IsCapacitor = true,
                PushEnabled = true,
                PushEndpoint = "https://ntfy.example.test/up_channel_1",
                PushP256dh = clientP256dh,
                PushAuth = clientAuth,
                PushSubscriptionType = PushSubscriptionType.UnifiedPush
            };
            _sessions.Save(upSession);

            // 1. Direct notification delivery succeeds even with expired license (never calls relay)
            await _sut.SendNotificationAsync(new PushNotificationRequest
            {
                UserId = "user-up-1",
                Title = "Alex Tremblay",
                Body = "Direct UnifiedPush message",
                Category = "chat",
                ThreadId = "chan-up"
            });

            // 2. Clear notification is delivered to UnifiedPush (unlike browser WebPush)
            await _sut.SendClearNotificationAsync("user-up-1", "chan-up");

            // 3. Test notification succeeds without Spokes Pass and reports RFC 8291 encryption
            var testResult = await _sut.SendDeviceTestNotificationAsync(new DeviceTestNotificationRequest
            {
                SubscriptionId = "sub-up-1",
                UserId = "user-up-1",
                Title = "Test Notification",
                Body = "UnifiedPush test",
                Category = "chat"
            });
            Assert.True(testResult.IsPayloadEncrypted);

            _mockHttpMessageHandler.Protected().Verify(
                "SendAsync",
                Times.Exactly(3),
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Post &&
                    req.RequestUri != null &&
                    req.RequestUri.ToString() == "https://ntfy.example.test/up_channel_1"),
                ItExpr.IsAny<CancellationToken>()
            );

            // 4. 410 Gone response clears the stale UnifiedPush subscription from DeviceSession
            _mockHttpMessageHandler.Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.Is<HttpRequestMessage>(r => r.RequestUri != null && r.RequestUri.ToString() == "https://ntfy.example.test/up_channel_1"),
                    ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Gone));

            await _sut.SendNotificationAsync(new PushNotificationRequest
            {
                UserId = "user-up-1",
                Title = "Expired",
                Body = "Should prune",
                Category = "chat"
            });

            var pruned = _sessions.GetById("sub-up-1");
            Assert.NotNull(pruned);
            Assert.False(pruned!.HasPush);
        }
    }

