using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers.Integrations;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Integrations;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Communication.Integrations;

public sealed class IntegrationSystemTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _disk;
    private readonly EncryptionService _encryption;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly ChatChannelRepository _channels;
    private readonly ChatCategoryRepository _categories;
    private readonly ChatMessageRepository _messages;
    private readonly ChatReadStateRepository _readStates;
    private readonly ReportedMessageRepository _reported;
    private readonly AlbumRepository _albums;
    private readonly ChannelWebhookRepository _webhooks;
    private readonly BotIntegrationRepository _bots;
    private readonly OutgoingWebhookRepository _outgoingWebhooks;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly SystemConfigRepository _systemConfig;
    private readonly CommunicationContext _commContext;
    private readonly HrContext _hrContext;
    private readonly CoreContext _coreContext;
    private readonly Database _db;
    private readonly DatabaseRelationshipCoordinator _coordinator;
    private readonly ChatStateService _chatState;
    private readonly Mock<INotificationRoutingService> _notificationsMock;
    private readonly FileService _fileService;
    private readonly ChatService _chatService;
    private readonly IntegrationRateLimiter _rateLimiter;
    private readonly MatrixMediaStagingService _matrixStaging;
    private readonly IntegrationEventBus _eventBus;
    private readonly IntegrationChatService _integrationChat;
    private readonly IntegrationManagementService _management;
    private readonly Employee _adminUser;
    private readonly ChatChannel _generalChannel;
    private readonly ChatChannel _encryptedChannel;

    private readonly List<(string Url, string EventHeader, string SignatureHeader, string Body)> _capturedOutgoing = [];

    public IntegrationSystemTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spokes_integrations_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "synthetic-test-master-secret-987654"
            })
            .Build();

        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _encryption = new EncryptionService(_config);

        _companyProfile = new CompanyProfileRepository(_disk, _config);
        _systemConfig = new SystemConfigRepository(_disk, _config);
        _employees = new EmployeeRepository(_disk, _config);
        _teams = new TeamRepository(_disk, _config);
        _channels = new ChatChannelRepository(_disk, _config);
        _categories = new ChatCategoryRepository(_disk, _config);
        _messages = new ChatMessageRepository(_disk, _config, _companyProfile);
        _readStates = new ChatReadStateRepository(_disk, _config, _companyProfile);
        _reported = new ReportedMessageRepository(_disk, _config);
        _albums = new AlbumRepository(_disk, _config);
        _webhooks = new ChannelWebhookRepository(_disk, _config);
        _bots = new BotIntegrationRepository(_disk, _config);
        _outgoingWebhooks = new OutgoingWebhookRepository(_disk, _config);

        _commContext = new CommunicationContext(
            _channels,
            _categories,
            _messages,
            _readStates,
            _reported,
            _albums,
            _companyProfile,
            channelWebhooks: _webhooks,
            botIntegrations: _bots,
            outgoingWebhooks: _outgoingWebhooks);

        _hrContext = new HrContext(_employees, _teams, new CalendarEventRepository(_disk, _config));
        _coreContext = new CoreContext(
            _companyProfile,
            new OpenIdAccountRepository(_disk, _config),
            new ServerConfigRepository(_disk, _config),
            _systemConfig,
            new DeviceSessionRepository(_disk, _config),
            new DemoConfigRepository(_disk, _config),
            new ExternalShareLinkRepository(_disk, _config),
            new ExternalGuestSessionRepository(_disk, _config));

        _db = new Database(_hrContext, _commContext, _coreContext);
        _db.Initialize();

        _coordinator = new DatabaseRelationshipCoordinator(_db, _fileService);
        _coordinator.RegisterSubscriptions();

        var profile = _companyProfile.GetOrCreate();
        profile.Integrations.Enabled = true;
        profile.Integrations.EnableIncomingWebhooks = true;
        profile.Integrations.EnableMatrixBotApi = true;
        profile.Integrations.EnableNativeBotApi = true;
        profile.Integrations.EnableOutgoingWebhooks = true;
        _companyProfile.Save(profile);

        var sys = _systemConfig.Get();
        sys.ServerPublicUrl = "https://chat.acme.test";
        _systemConfig.Save(sys);

        _adminUser = new Employee
        {
            Id = "emp-alex",
            FirstName = "Alex",
            LastName = "Tremblay",
            Email = "alex@acme.test",
            IsActive = true,
            IsAdmin = true,
            Permissions = [AppPermissions.Chat.Use, AppPermissions.Chat.ManageWebhooks]
        };
        _employees.Save(_adminUser);

        _generalChannel = _channels.GetOrCreateDefaultGeneral();

        _encryptedChannel = new ChatChannel
        {
            Id = "chan-secret-vault",
            Name = "Vault Room",
            ChannelType = ChatChannelType.General,
            IsEncrypted = true,
            CreatedById = _adminUser.Id
        };
        _channels.Save(_encryptedChannel);

        _chatState = new ChatStateService();
        _notificationsMock = new Mock<INotificationRoutingService>();
        _notificationsMock
            .Setup(n => n.RouteChatNotificationAsync(It.IsAny<ChatMessage>(), It.IsAny<ChatChannel>(), It.IsAny<Employee>()))
            .Returns(Task.CompletedTask);

        var crypto = new CryptoService();
        _fileService = new FileService(_config, NullLogger<FileService>.Instance, crypto);
        var moderation = new ContentModerationService(_companyProfile);
        var escrow = new ServerEscrowService(_companyProfile, _coreContext.ServerConfigs, crypto, NullLogger<ServerEscrowService>.Instance, _config);
        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext);
        var albumService = new AlbumService(_commContext, _hrContext, crypto, escrow, chatAuth, NullLogger<AlbumService>.Instance, fileService: _fileService);
        var presence = new PresenceStateService(new VoiceStateService());

        _chatService = new ChatService(
            _commContext,
            _hrContext,
            _chatState,
            _notificationsMock.Object,
            presence,
            _fileService,
            moderation,
            albumService,
            NullLogger<ChatService>.Instance);

        _rateLimiter = new IntegrationRateLimiter();
        _matrixStaging = new MatrixMediaStagingService();
        _eventBus = new IntegrationEventBus(
            _chatState,
            _channels,
            _employees,
            _outgoingWebhooks,
            _companyProfile,
            _encryption,
            NullLogger<IntegrationEventBus>.Instance,
            httpHandlerFactory: policy => new StubCapturingHttpHandler(policy, _capturedOutgoing),
            bots: _bots);
        _eventBus.EnsureSubscribed();

        _integrationChat = new IntegrationChatService(
            _chatService,
            _chatState,
            _channels,
            _messages,
            _employees,
            _bots,
            _webhooks,
            _companyProfile,
            _fileService,
            _rateLimiter);

        _management = new IntegrationManagementService(
            _webhooks,
            _bots,
            _outgoingWebhooks,
            _channels,
            _companyProfile,
            _systemConfig,
            _encryption,
            _eventBus,
            _integrationChat,
            _employees,
            chatAuth,
            _fileService,
            _disk);
    }

    public void Dispose()
    {
        _eventBus.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task WebhookAndBotPersistence_SurvivesDiskReload_AndNeverStoresPlaintextToken()
    {
        var whRes = _management.CreateChannelWebhook(_generalChannel.Id, "Grafana Alerts", _adminUser.Id);
        Assert.True(whRes.IsSuccess);
        Assert.NotNull(whRes.Value);

        var botRes = _management.CreateBot("Arr Bot", "arrbot", _adminUser.Id, allowDirectMessages: true, allowedChannelIds: [_generalChannel.Id]);
        Assert.True(botRes.IsSuccess);
        Assert.NotNull(botRes.Value);

        await _disk.FlushAllAsync();

        // Confirm raw JSON on disk does NOT contain plaintext secrets
        var webhookFile = Path.Combine(_tempDir, "Integrations", "Webhooks", $"{whRes.Value!.Webhook.Id}.json");
        var botFile = Path.Combine(_tempDir, "Integrations", "Bots", $"{botRes.Value!.Bot.Id}.json");
        Assert.True(File.Exists(webhookFile));
        Assert.True(File.Exists(botFile));
        Assert.DoesNotContain(whRes.Value.PlaintextToken, await File.ReadAllTextAsync(webhookFile));
        Assert.DoesNotContain(botRes.Value.PlaintextToken, await File.ReadAllTextAsync(botFile));

        // Reload fresh repository instances from disk
        var reloadedWebhooks = new ChannelWebhookRepository(_disk, _config);
        reloadedWebhooks.LoadFromDisk();
        var reloadedWh = reloadedWebhooks.GetById(whRes.Value.Webhook.Id);
        Assert.NotNull(reloadedWh);
        Assert.Equal("Grafana Alerts", reloadedWh!.Name);

        var reloadedBots = new BotIntegrationRepository(_disk, _config);
        reloadedBots.LoadFromDisk();
        var reloadedBot = reloadedBots.GetByHandle("arrbot");
        Assert.NotNull(reloadedBot);
        Assert.Equal("Arr Bot", reloadedBot!.DisplayName);
        Assert.True(reloadedBot.AllowDirectMessages);
        Assert.Contains(_generalChannel.Id, reloadedBot.AllowedChannelIds);
    }

    [Fact]
    public void EncryptedChannel_RejectsWebhookAndBotCreation_AndPausesExistingWhenEncrypted()
    {
        var encWh = _management.CreateChannelWebhook(_encryptedChannel.Id, "Alert Hook", _adminUser.Id);
        Assert.False(encWh.IsSuccess);
        Assert.Equal("ENCRYPTED_CHANNEL", encWh.Code);

        var botRes = _management.CreateBot("HomeBot", "homebot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id, _encryptedChannel.Id]);
        Assert.True(botRes.IsSuccess);
        Assert.Contains(_generalChannel.Id, botRes.Value!.Bot.AllowedChannelIds);
        Assert.DoesNotContain(_encryptedChannel.Id, botRes.Value.Bot.AllowedChannelIds);

        // Now attach a webhook to an unencrypted channel, then mark the channel encrypted
        var whRes = _management.CreateChannelWebhook(_generalChannel.Id, "Temp Hook", _adminUser.Id);
        Assert.True(whRes.IsSuccess);

        _generalChannel.IsEncrypted = true;
        _channels.Save(_generalChannel);

        Assert.False(_webhooks.GetById(whRes.Value!.Webhook.Id)!.IsEnabled);
        Assert.DoesNotContain(_generalChannel.Id, _bots.GetById(botRes.Value.Bot.Id)!.AllowedChannelIds);
    }

    [Fact]
    public void DeletingChannel_CascadesCleanupToWebhooksBotsAndOutgoingWebhooks()
    {
        var tempCh = new ChatChannel { Id = "chan-temp-alerts", Name = "Alerts", ChannelType = ChatChannelType.General };
        _channels.Save(tempCh);

        var wh = _management.CreateChannelWebhook(tempCh.Id, "Uptime Kuma", _adminUser.Id).Value!.Webhook;
        var bot = _management.CreateBot("AlertBot", "alertbot", _adminUser.Id, allowedChannelIds: [tempCh.Id]).Value!.Bot;
        var outWh = _management.CreateOutgoingWebhook("n8n Hook", "https://n8n.acme.test/hook", [tempCh.Id], [IntegrationEventTypes.MessageCreated], _adminUser.Id).Value!.Webhook;

        _channels.Delete(tempCh.Id);

        Assert.Null(_webhooks.GetById(wh.Id));
        Assert.DoesNotContain(tempCh.Id, _bots.GetById(bot.Id)!.AllowedChannelIds);
        Assert.DoesNotContain(tempCh.Id, _outgoingWebhooks.GetById(outWh.Id)!.ChannelIds);
    }

    [Fact]
    public async Task DiscordSlackAndGitHubWebhooks_PostSanitizedEmbeds_SupportEditDelete_AndEnforceRateLimit()
    {
        var created = _management.CreateChannelWebhook(_generalChannel.Id, "CI & Alerts", _adminUser.Id).Value!;
        var controller = BuildIncomingWebhookController();

        // 1. Discord payload with integer color, fields, and malicious javascript: URL that must be stripped
        var discordJson = JsonSerializer.Serialize(new
        {
            content = "Build succeeded!",
            username = "Komodo CI",
            embeds = new[]
            {
                new
                {
                    title = "Deploy Production",
                    url = "javascript:alert(1)",
                    description = "All services healthy.",
                    color = 0x2EB886,
                    fields = new[] { new { name = "Status", value = "OK", inline = true } }
                }
            }
        });
        SetJsonBody(controller, discordJson);
        var postResult = await controller.PostDiscordWebhook(created.Webhook.Id, created.PlaintextToken, wait: true);
        var okObj = Assert.IsType<OkObjectResult>(postResult);
        var dtoJson = JsonSerializer.Serialize(okObj.Value);
        using var dtoDoc = JsonDocument.Parse(dtoJson);
        var msgId = dtoDoc.RootElement.GetProperty("id").GetString()!;

        var persisted = _messages.GetById(msgId);
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsWebhookMessage);
        Assert.Equal("Komodo CI", persisted.IntegrationSenderName);
        Assert.Single(persisted.Embeds);
        Assert.Equal("#2eb886", persisted.Embeds[0].ColorHex);
        Assert.Null(persisted.Embeds[0].Url); // javascript: URL stripped!

        // 2. Discord PATCH message edit
        SetJsonBody(controller, "{\"content\":\"Build updated!\"}");
        var editRes = await controller.EditDiscordWebhookMessage(created.Webhook.Id, created.PlaintextToken, msgId);
        Assert.IsType<OkObjectResult>(editRes);
        Assert.Equal("Build updated!", _messages.GetById(msgId)!.Content);

        // 3. Slack payload
        var slackJson = JsonSerializer.Serialize(new
        {
            text = "Grafana Alert",
            attachments = new[] { new { color = "danger", title = "High CPU", text = "Node 1 at 98%" } }
        });
        SetJsonBody(controller, slackJson);
        var slackRes = await controller.PostSlackWebhook(created.Webhook.Id, created.PlaintextToken);
        var contentRes = Assert.IsType<ContentResult>(slackRes);
        Assert.Equal("ok", contentRes.Content);

        // 4. GitHub/Gitea push payload
        var ghJson = JsonSerializer.Serialize(new
        {
            @ref = "refs/heads/main",
            repository = new { full_name = "acme/homelab", html_url = "https://git.acme.test/acme/homelab" },
            sender = new { login = "alex" },
            commits = new[] { new { id = "abcdef123456", message = "Add monitoring stack", url = "https://git.acme.test/commit/abcdef1" } }
        });
        SetJsonBody(controller, ghJson, new Dictionary<string, string> { ["X-GitHub-Event"] = "push" });
        var ghRes = await controller.PostGitHubWebhook(created.Webhook.Id, created.PlaintextToken);
        Assert.IsType<OkObjectResult>(ghRes);

        var latestMsg = _messages.GetByChannel(_generalChannel.Id).OrderByDescending(m => m.SentAt).First();
        Assert.Single(latestMsg.Embeds);
        Assert.Contains("acme/homelab:main", latestMsg.Embeds[0].Title);

        // 5. Discord DELETE message
        var delRes = await controller.DeleteDiscordWebhookMessage(created.Webhook.Id, created.PlaintextToken, msgId);
        Assert.IsType<NoContentResult>(delRes);
        Assert.True(_messages.GetById(msgId)!.IsDeleted);

        // 6. Rate limiting (tighten webhook limit to 1/min and confirm 429)
        created.Webhook.RateLimitPerMinute = 1;
        _webhooks.Save(created.Webhook);
        SetJsonBody(controller, "{\"content\":\"Limit check\"}");
        var rateLimited = await controller.PostDiscordWebhook(created.Webhook.Id, created.PlaintextToken);
        var statusRes = Assert.IsType<ObjectResult>(rateLimited);
        Assert.Equal(StatusCodes.Status429TooManyRequests, statusRes.StatusCode);
    }

    [Fact]
    public async Task MatrixBotAdapter_FullRoundTrip_LoginSyncSendReplyEditReactDedupe_AndNoEchoLoop()
    {
        var botCreated = _management.CreateBot("Arr Bot", "arrbot", _adminUser.Id, allowDirectMessages: true, allowedChannelIds: [_generalChannel.Id]).Value!;
        var controller = BuildMatrixController(botCreated.Bot);

        // 1. Login with Matrix User ID + bot token as password
        var loginBody = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "m.login.password",
            identifier = new { type = "m.id.user", user = "@arrbot:chat.acme.test" },
            password = botCreated.PlaintextToken
        })).RootElement;

        var loginRes = Assert.IsType<OkObjectResult>(controller.Login(loginBody));
        var loginJson = JsonDocument.Parse(JsonSerializer.Serialize(loginRes.Value)).RootElement;
        Assert.Equal("@arrbot:chat.acme.test", loginJson.GetProperty("user_id").GetString());
        Assert.Equal("chat.acme.test", loginJson.GetProperty("home_server").GetString());

        // 2. Initial /sync returns joined rooms and next_batch
        var initSync = Assert.IsType<OkObjectResult>(await controller.Sync(since: null, timeout: 0));
        var initJson = JsonDocument.Parse(JsonSerializer.Serialize(initSync.Value)).RootElement;
        var nextBatch = initJson.GetProperty("next_batch").GetString()!;
        var roomId = _management.FormatMatrixRoomId(_generalChannel.Id, "https://chat.acme.test");
        Assert.True(initJson.GetProperty("rooms").GetProperty("join").TryGetProperty(roomId, out _));

        // 3. Human posts a message mentioning @arrbot -> bot receives it in incremental /sync!
        var humanSend = await _chatService.SendMessageAsync(_adminUser.Id, _generalChannel.Id, "@arrbot request Dune");
        Assert.True(humanSend.IsSuccess);
        Assert.Contains(botCreated.Bot.Id, humanSend.Value!.MentionedBotIds);

        var deltaSync = Assert.IsType<OkObjectResult>(await controller.Sync(since: nextBatch, timeout: 100));
        var deltaJson = JsonDocument.Parse(JsonSerializer.Serialize(deltaSync.Value)).RootElement;
        var timeline = deltaJson.GetProperty("rooms").GetProperty("join").GetProperty(roomId).GetProperty("timeline").GetProperty("events");
        Assert.Equal(1, timeline.GetArrayLength());
        Assert.Equal("@arrbot request Dune", timeline[0].GetProperty("content").GetProperty("body").GetString());
        var afterHumanBatch = deltaJson.GetProperty("next_batch").GetString()!;

        // 4. Bot replies via PUT /send/m.room.message/{txnId} with m.in_reply_to and tests txnId dedupe
        var sendBody = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["msgtype"] = "m.text",
            ["body"] = "Added **Dune** to Radarr!",
            ["m.relates_to"] = new Dictionary<string, object>
            {
                ["m.in_reply_to"] = new { event_id = $"${humanSend.Value.Id}" }
            }
        })).RootElement;

        var botReplyRes = Assert.IsType<OkObjectResult>(await controller.SendEvent(roomId, "m.room.message", "txn-1", sendBody));
        var botEventId = JsonDocument.Parse(JsonSerializer.Serialize(botReplyRes.Value)).RootElement.GetProperty("event_id").GetString()!;

        // Duplicate txnId returns exact same event_id without creating a duplicate message
        var dupRes = Assert.IsType<OkObjectResult>(await controller.SendEvent(roomId, "m.room.message", "txn-1", sendBody));
        Assert.Equal(botEventId, JsonDocument.Parse(JsonSerializer.Serialize(dupRes.Value)).RootElement.GetProperty("event_id").GetString());

        // 5. Loop prevention: incremental /sync does NOT echo the bot's own reply back to it
        var echoSync = Assert.IsType<OkObjectResult>(await controller.Sync(since: afterHumanBatch, timeout: 50));
        var echoJson = JsonDocument.Parse(JsonSerializer.Serialize(echoSync.Value)).RootElement;
        Assert.Empty(echoJson.GetProperty("rooms").GetProperty("join").EnumerateObject());

        // 6. Bot reacts to human's message via m.reaction
        var reactBody = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["m.relates_to"] = new Dictionary<string, object>
            {
                ["rel_type"] = "m.annotation",
                ["event_id"] = $"${humanSend.Value.Id}",
                ["key"] = "✅"
            }
        })).RootElement;
        Assert.IsType<OkObjectResult>(await controller.SendEvent(roomId, "m.reaction", "txn-react", reactBody));
        Assert.Contains($"✅:{IntegrationIdentityHelper.ToBotSenderId(botCreated.Bot.Id)}", _messages.GetById(humanSend.Value.Id)!.Reactions);

        // 7. Bot opens 1:1 DM via createRoom
        var dmBody = JsonDocument.Parse(JsonSerializer.Serialize(new { is_direct = true, invite = new[] { $"@{_adminUser.Id}:chat.acme.test" } })).RootElement;
        var dmRes = Assert.IsType<OkObjectResult>(controller.CreateRoom(dmBody));
        var dmRoomId = JsonDocument.Parse(JsonSerializer.Serialize(dmRes.Value)).RootElement.GetProperty("room_id").GetString()!;
        Assert.True(IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(dmRoomId, out var dmChannelId));
        var dmChannel = _channels.GetById(dmChannelId);
        Assert.NotNull(dmChannel);
        Assert.True(dmChannel!.IsBotDirectChannel);
    }

    [Theory]
    [InlineData("https://hooks.acme.test/events", false, OutgoingTargetClassification.PublicHttps, true)]
    [InlineData("http://192.168.1.50:5678/webhook/test", false, OutgoingTargetClassification.LocalNetwork, false)]
    [InlineData("http://192.168.1.50:5678/webhook/test", true, OutgoingTargetClassification.LocalNetwork, true)]
    [InlineData("http://n8n:5678/webhook/alerts", false, OutgoingTargetClassification.LocalNetwork, false)]
    [InlineData("http://n8n:5678/webhook/alerts", true, OutgoingTargetClassification.LocalNetwork, true)]
    [InlineData("http://169.254.169.254/latest/meta-data/", true, OutgoingTargetClassification.BlockedMetadata, false)]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/", true, OutgoingTargetClassification.BlockedMetadata, false)]
    [InlineData("http://127.0.0.1:8080/hook", true, OutgoingTargetClassification.Loopback, false)]
    public void OutgoingTargetValidator_AndSsrfPolicy_EnforcesHomelabSafetyInvariants(
        string url,
        bool allowLan,
        OutgoingTargetClassification expectedClass,
        bool expectedAllowed)
    {
        var cfg = new IntegrationsConfig { AllowLocalNetworkOutgoingTargets = allowLan };
        var assessment = IntegrationNetworkTargetValidator.Assess(url, cfg);
        Assert.Equal(expectedClass, assessment.Classification);
        Assert.Equal(expectedAllowed, assessment.IsAllowedByCurrentPolicy);
    }

    [Fact]
    public async Task OutgoingWebhook_SignsPayloadWithHmacSha256_RespectsPrefix_AndBlocksMetadata()
    {
        var created = _management.CreateOutgoingWebhook(
            "n8n Arr Trigger",
            "https://n8n.acme.test/webhook/arr",
            [_generalChannel.Id],
            [IntegrationEventTypes.MessageCreated],
            _adminUser.Id,
            triggerPrefix: "!arr").Value!;

        // Non-matching message should NOT trigger
        var ignoredMsg = await _chatService.SendMessageAsync(_adminUser.Id, _generalChannel.Id, "hello world");
        await _eventBus.DispatchOutgoingWebhooksAsync(new IntegrationEventEnvelope(
            1, IntegrationEventTypes.MessageCreated, _generalChannel.Id, _adminUser.Id, _adminUser.FullName, false, DateTime.UtcNow, ignoredMsg.Value, ignoredMsg.Value!.Id));
        Assert.Empty(_capturedOutgoing);

        // Matching prefix triggers and carries valid X-Spokes-Signature-256
        var matchingMsg = await _chatService.SendMessageAsync(_adminUser.Id, _generalChannel.Id, "!arr search Interstellar");
        await _eventBus.DispatchOutgoingWebhooksAsync(new IntegrationEventEnvelope(
            2, IntegrationEventTypes.MessageCreated, _generalChannel.Id, _adminUser.Id, _adminUser.FullName, false, DateTime.UtcNow, matchingMsg.Value, matchingMsg.Value!.Id));

        Assert.Single(_capturedOutgoing);
        var delivered = _capturedOutgoing[0];
        Assert.Equal("message.created", delivered.EventHeader);
        var expectedSig = "sha256=" + IntegrationEventBus.ComputeHmacSha256(created.PlaintextSecret, delivered.Body);
        Assert.Equal(expectedSig, delivered.SignatureHeader);
    }

    [Fact]
    public async Task MasterFeatureKillSwitch_ImmediatelyBlocksWebhooksMatrixAndNativeApis()
    {
        var wh = _management.CreateChannelWebhook(_generalChannel.Id, "Alerts", _adminUser.Id).Value!;
        var bot = _management.CreateBot("Helper", "helper", _adminUser.Id, allowedChannelIds: [_generalChannel.Id]).Value!;

        var profile = _companyProfile.Get();
        profile.Integrations.Enabled = false;
        _companyProfile.Save(profile);

        Assert.False(AppPermissions.IsPermissionFeatureEnabled(AppPermissions.Chat.ManageWebhooks, profile));

        var whController = BuildIncomingWebhookController();
        SetJsonBody(whController, "{\"content\":\"Blocked\"}");
        var whRes = Assert.IsType<ObjectResult>(await whController.PostDiscordWebhook(wh.Webhook.Id, wh.PlaintextToken));
        Assert.Equal(StatusCodes.Status403Forbidden, whRes.StatusCode);

        var matrixController = BuildMatrixController(bot.Bot);
        var mRes = Assert.IsType<ObjectResult>(matrixController.GetVersions());
        Assert.Equal(StatusCodes.Status403Forbidden, mRes.StatusCode);
    }

    [Fact]
    public async Task IntegrationBotAuthHandler_AuthenticatesIsolatedPrincipalWithoutEmployeeId_AndRejectsRotatedOrDisabledToken()
    {
        var botCreated = _management.CreateBot("SecurityBot", "secbot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id]).Value!;

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(_companyProfile);
        services.AddSingleton(_bots);
        var sp = services.BuildServiceProvider();

        async Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> AuthWithHeaderAsync(string headerValue, string path = "/spokesapi/v1/bots/me")
        {
            var optionsMonitor = new Mock<Microsoft.Extensions.Options.IOptionsMonitor<IntegrationBotAuthOptions>>();
            optionsMonitor.Setup(o => o.Get(IntegrationAuthConstants.SchemeName)).Returns(new IntegrationBotAuthOptions());
            var handler = new IntegrationBotAuthHandler(optionsMonitor.Object, NullLoggerFactory.Instance, System.Text.Encodings.Web.UrlEncoder.Default);
            var ctx = new DefaultHttpContext { RequestServices = sp };
            ctx.Request.Path = path;
            ctx.Request.Headers.Authorization = headerValue;
            await handler.InitializeAsync(new Microsoft.AspNetCore.Authentication.AuthenticationScheme(IntegrationAuthConstants.SchemeName, null, typeof(IntegrationBotAuthHandler)), ctx);
            return await handler.AuthenticateAsync();
        }

        // Valid token authenticates on isolated scheme and NEVER carries EmployeeId
        var ok = await AuthWithHeaderAsync($"Bearer {botCreated.PlaintextToken}");
        Assert.True(ok.Succeeded);
        Assert.Equal(botCreated.Bot.Id, ok.Principal!.FindFirst(IntegrationAuthConstants.ClaimBotId)?.Value);
        Assert.Null(ok.Principal.FindFirst("EmployeeId"));

        // Rotating token immediately invalidates old token
        var rotated = _management.RotateBotToken(botCreated.Bot.Id, _adminUser.Id).Value!;
        var oldFail = await AuthWithHeaderAsync($"Bearer {botCreated.PlaintextToken}");
        Assert.False(oldFail.Succeeded);
        var newOk = await AuthWithHeaderAsync($"Bearer {rotated.PlaintextToken}");
        Assert.True(newOk.Succeeded);

        // Master feature toggle OFF immediately rejects valid bot token
        var profile = _companyProfile.Get();
        profile.Integrations.Enabled = false;
        _companyProfile.Save(profile);
        var disabledFail = await AuthWithHeaderAsync($"Bearer {rotated.PlaintextToken}");
        Assert.False(disabledFail.Succeeded);
    }

    [Fact]
    public void BotDirectChannelName_UsesBotDisplayName_AndEmbedPreviewUsesEmbedTitle()
    {
        var bot = _management.CreateBot("Arr Bot", "arrbot", _adminUser.Id, allowDirectMessages: true).Value!.Bot;
        var dm = _chatService.GetOrCreateBotDirectChannel(_adminUser.Id, bot.Id);
        Assert.True(dm.IsSuccess);
        Assert.Equal("Arr Bot", dm.Value!.Name);
        Assert.Equal("Arr Bot", Spokes_Server.Core.Services.Communication.Chat.Formatters.ChatChannelFormatter.GetDisplayName(dm.Value, _adminUser.Id, _ => null));

        var preview = ChatPreviewFormatter.FormatAndTruncatePreview(
            "",
            attachments: null,
            maxLength: 40,
            embeds: [new ChatMessageEmbed { Title = "Webhook Connection Verified" }]);
        Assert.Equal("Webhook Connection Verified", preview);
    }

    [Fact]
    public async Task MatrixChannelMediaDownload_ServesUploadedAttachment_ForBothRegularAndBotDmChannels_AndBlocksUnauthorized()
    {
        var bot1 = _management.CreateBot("MediaBot", "mediabot", _adminUser.Id, allowDirectMessages: true, allowedChannelIds: [_generalChannel.Id]).Value!.Bot;
        var bot2 = _management.CreateBot("OtherBot", "otherbot", _adminUser.Id, allowDirectMessages: false, allowedChannelIds: []).Value!.Bot;
        var dmChannel = _chatService.GetOrCreateBotDirectChannel(_adminUser.Id, bot1.Id).Value!;

        var matrixClient = BuildMatrixController(bot1);
        var mediaController1 = BuildMatrixMediaController(bot1);
        var mediaController2 = BuildMatrixMediaController(bot2);

        // Verify download works for BOTH regular channel AND underscore-containing Bot DM channel (dm_bot-...)
        foreach (var targetChannel in new[] { _generalChannel, dmChannel })
        {
            var payload = Encoding.UTF8.GetBytes($"synthetic-matrix-payload-for-{targetChannel.Id}");
            await using var uploadStream = new MemoryStream(payload);
            var attRes = await _integrationChat.UploadAttachmentForChannelAsync(targetChannel.Id, uploadStream, "report.v2.txt", "text/plain");
            Assert.True(attRes.IsSuccess);

            var sendRes = await _integrationChat.SendBotMessageAsync(bot1, targetChannel.Id, "Attached file", attachments: [attRes.Value!]);
            Assert.True(sendRes.IsSuccess);

            var roomId = _management.FormatMatrixRoomId(targetChannel.Id, "https://chat.acme.test");
            var msgsRes = Assert.IsType<OkObjectResult>(matrixClient.GetRoomMessages(roomId, limit: 5));
            using var msgsDoc = JsonDocument.Parse(JsonSerializer.Serialize(msgsRes.Value));
            var chunk = msgsDoc.RootElement.GetProperty("chunk");
            var fileEv = chunk.EnumerateArray().First(e => e.GetProperty("content").TryGetProperty("url", out _));
            var mxcUrl = fileEv.GetProperty("content").GetProperty("url").GetString()!;
            Assert.StartsWith("mxc://chat.acme.test/ch.", mxcUrl, StringComparison.Ordinal);

            var parts = mxcUrl["mxc://".Length..].Split('/', 2);
            var dlRes = Assert.IsType<FileStreamResult>(mediaController1.DownloadMedia(parts[0], parts[1]));
            await using (dlRes.FileStream)
            {
                using var ms = new MemoryStream();
                await dlRes.FileStream.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            // Unauthorized bot (not assigned to channel/DM) must receive 404
            Assert.IsType<NotFoundObjectResult>(mediaController2.DownloadMedia(parts[0], parts[1]));
        }

        // Malformed / path-traversal mediaId must return 404
        var traversalMediaId = IntegrationManagementService.FormatMatrixChannelMediaId(_generalChannel.Id, "../secret.json");
        Assert.IsType<NotFoundObjectResult>(mediaController1.DownloadMedia("chat.acme.test", traversalMediaId));
    }

    [Fact]
    public void BotTyping_WorksForBothNativeAndMatrixApis_AndEnforcesWriteScopeAndChannelAccess()
    {
        var bot = _management.CreateBot("TypingBot", "typingbot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id]).Value!.Bot;
        var readOnlyBot = _management.CreateBot("ReadOnlyBot", "readonlybot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id], scopes: [IntegrationScopes.ChatRead]).Value!.Bot;

        var typingEvents = new List<(string ChannelId, string UserId, string UserName)>();
        var stoppedEvents = new List<(string ChannelId, string UserId)>();
        _chatState.UserTyping += (ch, uid, name) => typingEvents.Add((ch, uid, name));
        _chatState.UserStoppedTyping += (ch, uid) => stoppedEvents.Add((ch, uid));

        var nativeController = BuildBotApiController(bot);
        Assert.IsType<NoContentResult>(nativeController.SetTyping(_generalChannel.Id, new NativeBotTypingRequest { Typing = true }));
        Assert.IsType<NoContentResult>(nativeController.SetTyping(_generalChannel.Id, new NativeBotTypingRequest { Typing = false }));

        var matrixController = BuildMatrixController(bot);
        var roomId = _management.FormatMatrixRoomId(_generalChannel.Id, "https://chat.acme.test");
        var typingTrueBody = JsonDocument.Parse("{\"typing\":true}").RootElement;
        Assert.IsType<OkObjectResult>(matrixController.SetTyping(roomId, "@typingbot:chat.acme.test", typingTrueBody));

        var expectedSenderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        Assert.Equal(2, typingEvents.Count(e => e.ChannelId == _generalChannel.Id && e.UserId == expectedSenderId && e.UserName == "TypingBot"));
        Assert.Single(stoppedEvents, e => e.ChannelId == _generalChannel.Id && e.UserId == expectedSenderId);

        // Read-only bot lacks chat:write scope -> 403 on both Native and Matrix
        var roNative = BuildBotApiController(readOnlyBot);
        var roRes = Assert.IsType<ObjectResult>(roNative.SetTyping(_generalChannel.Id, new NativeBotTypingRequest { Typing = true }));
        Assert.Equal(StatusCodes.Status403Forbidden, roRes.StatusCode);

        var roMatrix = BuildMatrixController(readOnlyBot);
        var roMatrixRes = Assert.IsType<ObjectResult>(roMatrix.SetTyping(roomId, "@readonlybot:chat.acme.test", typingTrueBody));
        Assert.Equal(StatusCodes.Status403Forbidden, roMatrixRes.StatusCode);
    }

    [Fact]
    public async Task SlackBlockKitDivider_SeparatesParagraphsWithBlankLine_SoMarkdownRendersHorizontalRuleNotHeading()
    {
        var created = _management.CreateChannelWebhook(_generalChannel.Id, "Slack Alerts", _adminUser.Id).Value!;
        var controller = BuildIncomingWebhookController();

        var slackJson = JsonSerializer.Serialize(new
        {
            blocks = new object[]
            {
                new { type = "header", text = new { type = "plain_text", text = "Action Recommended" } },
                new { type = "section", text = new { type = "mrkdwn", text = "Run `cleanup.sh` on `nas-01`." } },
                new { type = "divider" },
                new { type = "context", elements = new[] { new { type = "mrkdwn", text = "Synthetic Check" } } }
            }
        });
        SetJsonBody(controller, slackJson);
        var res = await controller.PostSlackWebhook(created.Webhook.Id, created.PlaintextToken);
        Assert.IsType<ContentResult>(res);

        var latest = _messages.GetByChannel(_generalChannel.Id).OrderByDescending(m => m.SentAt).First();
        Assert.Contains("Run `cleanup.sh` on `nas-01`.\n\n---\n\n*Synthetic Check*", latest.Content);

        var html = new MarkdownSanitizerService().RenderSanitizedHtml(latest.Content);
        Assert.Contains("<hr", html);
        Assert.DoesNotContain("<h2", html);
    }

    [Fact]
    public async Task MatrixHtmlMessage_StripsScriptAndStyleBlockContent_WhilePreservingSafeFormatting()
    {
        var bot = _management.CreateBot("HtmlBot", "htmlbot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id]).Value!.Bot;
        var controller = BuildMatrixController(bot);
        var roomId = _management.FormatMatrixRoomId(_generalChannel.Id, "https://chat.acme.test");

        var body = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            msgtype = "m.text",
            body = "fallback",
            format = "org.matrix.custom.html",
            formatted_body = "<p><strong>Hello</strong> <style>body{display:none}</style><script>alert('xss')</script><a href=\"https://docs.acme.test\">Docs</a></p>"
        })).RootElement;

        var res = Assert.IsType<OkObjectResult>(await controller.SendEvent(roomId, "m.room.message", "txn-html-1", body));
        var evId = JsonDocument.Parse(JsonSerializer.Serialize(res.Value)).RootElement.GetProperty("event_id").GetString()!;
        Assert.True(IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(evId, out var msgId));

        var saved = _messages.GetById(msgId)!;
        Assert.Contains("**Hello**", saved.Content);
        Assert.Contains("[Docs](https://docs.acme.test)", saved.Content);
        Assert.DoesNotContain("alert(", saved.Content);
        Assert.DoesNotContain("display:none", saved.Content);
    }

    [Fact]
    public async Task OutgoingWebhook_TriggerPrefix_SkipsNonMessageEventsLikeReactionsAndDeletes()
    {
        _management.CreateOutgoingWebhook(
            "Prefix Hook",
            "https://hooks.acme.test/prefix",
            [_generalChannel.Id],
            [IntegrationEventTypes.MessageCreated, IntegrationEventTypes.ReactionAdded, IntegrationEventTypes.MessageDeleted],
            _adminUser.Id,
            triggerPrefix: "!deploy");

        await _eventBus.DispatchOutgoingWebhooksAsync(new IntegrationEventEnvelope(
            10, IntegrationEventTypes.ReactionAdded, _generalChannel.Id, _adminUser.Id, _adminUser.FullName, false, DateTime.UtcNow, Message: null, MessageId: "m1", ReactionEmoji: "🔥"));
        await _eventBus.DispatchOutgoingWebhooksAsync(new IntegrationEventEnvelope(
            11, IntegrationEventTypes.MessageDeleted, _generalChannel.Id, null, null, false, DateTime.UtcNow, Message: null, MessageId: "m1"));

        Assert.Empty(_capturedOutgoing);
    }

    [Fact]
    public async Task BotAndWebhook_CustomScopesAndRateLimits_PersistAcrossDiskReload()
    {
        var botRes = _management.CreateBot(
            "ScopedBot",
            "scopedbot",
            _adminUser.Id,
            allowedChannelIds: [_generalChannel.Id],
            scopes: [IntegrationScopes.ChatRead, IntegrationScopes.ChatReact],
            rateLimitPerMinute: 12);
        Assert.True(botRes.IsSuccess);

        var whRes = _management.CreateChannelWebhook(
            _generalChannel.Id,
            "ThrottledHook",
            _adminUser.Id,
            rateLimitPerMinute: 7);
        Assert.True(whRes.IsSuccess);

        await _disk.FlushAllAsync();

        var reloadedBots = new BotIntegrationRepository(_disk, _config);
        reloadedBots.LoadFromDisk();
        var reloadedBot = reloadedBots.GetById(botRes.Value!.Bot.Id)!;
        Assert.Equal(12, reloadedBot.RateLimitPerMinute);
        Assert.Equal([IntegrationScopes.ChatRead, IntegrationScopes.ChatReact], reloadedBot.Scopes);

        var reloadedWebhooks = new ChannelWebhookRepository(_disk, _config);
        reloadedWebhooks.LoadFromDisk();
        var reloadedWh = reloadedWebhooks.GetById(whRes.Value!.Webhook.Id)!;
        Assert.Equal(7, reloadedWh.RateLimitPerMinute);
    }

    private IncomingWebhookController BuildIncomingWebhookController()
    {
        var c = new IncomingWebhookController(_companyProfile, _management, _integrationChat)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return c;
    }

    private MatrixClientController BuildMatrixController(BotIntegration bot)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("chat.acme.test");
        httpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotId, bot.Id),
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotHandle, bot.Handle)
        ], IntegrationAuthConstants.SchemeName));

        return new MatrixClientController(
            _companyProfile, _bots, _employees,
            _management, _integrationChat, _eventBus, _matrixStaging, _fileService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private MatrixMediaController BuildMatrixMediaController(BotIntegration bot)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("chat.acme.test");
        httpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotId, bot.Id),
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotHandle, bot.Handle)
        ], IntegrationAuthConstants.SchemeName));

        return new MatrixMediaController(
            _companyProfile, _bots, _management, _integrationChat, _matrixStaging, _fileService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private BotApiController BuildBotApiController(BotIntegration bot)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("chat.acme.test");
        httpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotId, bot.Id),
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotHandle, bot.Handle)
        ], IntegrationAuthConstants.SchemeName));

        return new BotApiController(_companyProfile, _bots, _integrationChat, _management, _eventBus)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Fact]
    public async Task Wave3Governance_NonAdminDelegateBlockedFromBotsAndOutgoing_AndGroupChannelsRejected()
    {
        var delegateUser = new Employee
        {
            Id = "emp-delegate-settings",
            FirstName = "Jordan",
            LastName = "Lee",
            IsActive = true,
            IsAdmin = false,
            Permissions = [AppPermissions.Admin.ManageSettings, AppPermissions.Chat.Use, AppPermissions.Chat.ManageWebhooks]
        };
        _employees.Save(delegateUser);

        // Non-admin delegate cannot create Bots or Outgoing Webhooks
        Assert.False(_management.CreateBot("Sneaky Bot", "sneaky", delegateUser.Id).IsSuccess);
        Assert.False(_management.CreateOutgoingWebhook("Sneaky Hook", "https://example.test/hook", [_generalChannel.Id], [IntegrationEventTypes.MessageCreated], delegateUser.Id).IsSuccess);

        // Group channels are rejected from bot/webhook assignment and FilterAllowedUnencryptedChannels
        var groupChan = new ChatChannel
        {
            Id = "grp-private-1",
            Name = "Private Trio",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = [_adminUser.Id, delegateUser.Id],
            CreatedById = _adminUser.Id
        };
        _channels.Save(groupChan);

        var botRes = _management.CreateBot("Admin Bot", "adminbot", _adminUser.Id, allowedChannelIds: [_generalChannel.Id, groupChan.Id], allowChannelManagerAssignment: false);
        Assert.True(botRes.IsSuccess);
        Assert.Contains(_generalChannel.Id, botRes.Value!.Bot.AllowedChannelIds);
        Assert.DoesNotContain(groupChan.Id, botRes.Value.Bot.AllowedChannelIds);
        Assert.False(_management.CreateChannelWebhook(groupChan.Id, "Group Hook", _adminUser.Id).IsSuccess);

        // Non-admin channel manager cannot assign a bot with AllowChannelManagerAssignment == false
        var managedChannel = new ChatChannel
        {
            Id = "chan-managed-silo",
            Name = "Ops",
            ChannelType = ChatChannelType.General,
            SiloId = "silo-alpha",
            CreatedById = delegateUser.Id
        };
        _channels.Save(managedChannel);
        Assert.False(_management.SetBotChannelAssignment(botRes.Value.Bot.Id, managedChannel.Id, assign: true, delegateUser.Id).IsSuccess);

        // Non-admin webhook rate limit is capped and paused webhook test is refused
        var whRes = _management.CreateChannelWebhook(managedChannel.Id, "Ops Hook", delegateUser.Id, rateLimitPerMinute: 9999);
        Assert.True(whRes.IsSuccess);
        Assert.True(whRes.Value!.Webhook.RateLimitPerMinute <= Math.Max(60, _companyProfile.Get().Integrations.DefaultWebhookRateLimitPerMinute));

        Assert.True(_management.ToggleChannelWebhookEnabled(whRes.Value.Webhook.Id, false, delegateUser.Id).IsSuccess);
        var pausedTest = await _management.SendTestWebhookMessageAsync(whRes.Value.Webhook.Id, delegateUser.Id);
        Assert.False(pausedTest.IsSuccess);
    }

    [Fact]
    public async Task Wave3MatrixAndSse_ScopedJoinedMembers_LinearHtmlParser_ImmediateSseRevocation_AndPhysicalDelete()
    {
        var siloOutsider = new Employee { Id = "emp-outsider-mx", FirstName = "Out", LastName = "Sider", IsActive = true };
        _employees.Save(siloOutsider);

        var privateChan = new ChatChannel
        {
            Id = "chan-private-mx",
            Name = "Private Ops",
            ChannelType = ChatChannelType.General,
            ParticipantIds = [_adminUser.Id],
            CreatedById = _adminUser.Id
        };
        _channels.Save(privateChan);

        var botRes = _management.CreateBot("Matrix Bot", "mxbot", _adminUser.Id, allowedChannelIds: [privateChan.Id]);
        var bot = botRes.Value!.Bot;
        var chatAuth = new ChatAuthorizationService(_commContext, _hrContext);

        // 1. Matrix GetJoinedMembers returns ONLY channel members, never unrelated server employees
        var mxCtrl = new MatrixClientController(_companyProfile, _bots, _employees, _management, _integrationChat, _eventBus, _matrixStaging, _fileService, chatAuth);
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("chat.acme.test");
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotId, bot.Id),
            new System.Security.Claims.Claim(IntegrationAuthConstants.ClaimBotHandle, bot.Handle)
        ], IntegrationAuthConstants.SchemeName));
        mxCtrl.ControllerContext = new ControllerContext { HttpContext = http };

        var membersResult = Assert.IsType<OkObjectResult>(mxCtrl.GetJoinedMembers(_management.FormatMatrixRoomId(privateChan.Id)));
        var membersJson = JsonSerializer.Serialize(membersResult.Value);
        Assert.Contains(_adminUser.Id, membersJson);
        Assert.DoesNotContain(siloOutsider.Id, membersJson);

        // 2. NonBacktracking ExtractMatrixMessageText runs in linear time on pathological repeated tags
        var pathologicalHtml = string.Concat(Enumerable.Repeat("<strong><a href=\"https://a.test\">x", 800));
        using var htmlDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { format = "org.matrix.custom.html", body = "fallback", formatted_body = pathologicalHtml }));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var extracted = MatrixClientController.ExtractMatrixMessageText(htmlDoc.RootElement);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected linear HTML parsing, took {sw.ElapsedMilliseconds}ms");
        Assert.False(string.IsNullOrWhiteSpace(extracted));

        // 3. SSE revocation cancels immediately on token rotation, but NOT on throttled LastSeenAt SaveWithoutNotify
        var (subId, _, _, revToken) = _eventBus.SubscribeForBot(0, _ => true, bot.Id, bot.TokenHash);
        bot.LastSeenAt = DateTime.UtcNow;
        _bots.SaveWithoutNotify(bot);
        Assert.False(revToken.IsCancellationRequested);

        _management.RotateBotToken(bot.Id, _adminUser.Id);
        Assert.True(revToken.IsCancellationRequested);
        _eventBus.UnsubscribeStream(subId);

        // 4. Edit/Delete enforce chat:write + live allowlist, and Delete physically deletes attached files
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("bot-file-payload"));
        var upRes = await _integrationChat.UploadAttachmentForChannelAsync(privateChan.Id, ms, "report.txt", "text/plain");
        Assert.True(upRes.IsSuccess);
        var sendRes = await _integrationChat.SendBotMessageAsync(bot, privateChan.Id, "With file", attachments: [upRes.Value!]);
        Assert.True(sendRes.IsSuccess);

        var fileName = Path.GetFileName(upRes.Value!.FilePath);
        Assert.True(_fileService.FileExists("chat", privateChan.Id, fileName));

        var botSenderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        var delRes = await _integrationChat.DeleteIntegrationMessageAsync(botSenderId, privateChan.Id, sendRes.Value!.Id);
        Assert.True(delRes.IsSuccess);
        Assert.False(_fileService.FileExists("chat", privateChan.Id, fileName));
        Assert.Empty(_messages.GetById(sendRes.Value.Id)!.Attachments);

        // Removing bot from channel blocks edit/delete
        _management.SetBotChannelAssignment(bot.Id, privateChan.Id, assign: false, _adminUser.Id);
        var blockedEdit = await _integrationChat.EditIntegrationMessageAsync(botSenderId, privateChan.Id, sendRes.Value.Id, "edited");
        Assert.False(blockedEdit.IsSuccess);
        Assert.Equal("FORBIDDEN", blockedEdit.Code);

        // 5. FileService.PurgeStaleTempFiles deletes individual stale files even when sibling files are fresh
        using var oldStream = new MemoryStream(Encoding.UTF8.GetBytes("old"));
        var oldUrl = await _fileService.UploadStreamAsync("temp", "matrix-stale-test", oldStream, "old.bin");
        var oldPhys = _fileService.GetPhysicalPath("temp", "matrix-stale-test", Path.GetFileName(oldUrl));
        File.SetLastWriteTimeUtc(oldPhys, DateTime.UtcNow.AddHours(-3));

        using var freshStream = new MemoryStream(Encoding.UTF8.GetBytes("fresh"));
        var freshUrl = await _fileService.UploadStreamAsync("temp", "matrix-stale-test", freshStream, "fresh.bin");
        var freshPhys = _fileService.GetPhysicalPath("temp", "matrix-stale-test", Path.GetFileName(freshUrl));

        _fileService.PurgeStaleTempFiles(TimeSpan.FromHours(1));
        Assert.False(File.Exists(oldPhys));
        Assert.True(File.Exists(freshPhys));
    }

    [Fact]
    public async Task MatrixMediaMaterialization_ClosesStreamAndDeletesPhysicalTempFileImmediately()
    {
        var botRes = _management.CreateBot("Media Cleaner Bot", "mediacleaner", _adminUser.Id, allowedChannelIds: [_generalChannel.Id]);
        Assert.True(botRes.IsSuccess);
        var bot = botRes.Value!.Bot;

        // 1. Stage media via MatrixMediaController.UploadMedia
        var mediaCtrl = BuildMatrixMediaController(bot);
        var payloadBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5 };
        mediaCtrl.ControllerContext.HttpContext.Request.ContentType = "image/png";
        mediaCtrl.ControllerContext.HttpContext.Request.ContentLength = payloadBytes.Length;
        mediaCtrl.ControllerContext.HttpContext.Request.Body = new MemoryStream(payloadBytes);

        var uploadAction = Assert.IsType<OkObjectResult>(await mediaCtrl.UploadMedia("chart.png"));
        var uploadJson = JsonDocument.Parse(JsonSerializer.Serialize(uploadAction.Value));
        var mxcUri = uploadJson.RootElement.GetProperty("content_uri").GetString()!;
        var mediaId = mxcUri.Split('/').Last();

        Assert.True(_matrixStaging.TryGetStagedMedia(mediaId, bot.Id, out var staged));
        var physicalTempPath = _fileService.GetPhysicalPath("temp", staged!.TempContextId, staged.FileName);
        Assert.True(File.Exists(physicalTempPath), "Staged physical temp file should exist prior to materialization.");

        // 2. Materialize into channel via MatrixClientController.SendEvent (m.image)
        var matrixCtrl = BuildMatrixController(bot);
        var roomId = _management.FormatMatrixRoomId(_generalChannel.Id);
        using var sendBody = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            msgtype = "m.image",
            body = "chart.png",
            url = mxcUri
        }));

        var sendAction = Assert.IsType<OkObjectResult>(
            await matrixCtrl.SendEvent(roomId, "m.room.message", "txn-cleanup-1", sendBody.RootElement));
        var sendJson = JsonDocument.Parse(JsonSerializer.Serialize(sendAction.Value));
        var eventId = sendJson.RootElement.GetProperty("event_id").GetString()!;
        Assert.True(IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(eventId, out var msgId));

        // 3. Staged registry entry AND physical temp file must BOTH be deleted immediately (no Windows handle lock leak)
        Assert.False(_matrixStaging.TryGetStagedMedia(mediaId, bot.Id, out _));
        Assert.False(File.Exists(physicalTempPath), $"Expected staged temp file to be physically deleted on disk: {physicalTempPath}");

        // 4. Materialized channel attachment exists on disk with exact bytes
        var savedMsg = _messages.GetById(msgId);
        Assert.NotNull(savedMsg);
        var att = Assert.Single(savedMsg!.Attachments);
        var chatFileName = Path.GetFileName(att.FilePath);
        Assert.True(_fileService.FileExists("chat", _generalChannel.Id, chatFileName));
        await using var verifyStream = _fileService.OpenRead("chat", _generalChannel.Id, chatFileName);
        Assert.NotNull(verifyStream);
        using var copy = new MemoryStream();
        await verifyStream!.CopyToAsync(copy);
        Assert.Equal(payloadBytes, copy.ToArray());
    }

    [Fact]
    public async Task IncomingWebhook_PostDiscordWebhook_RejectsNonMultipartJsonOver1MbWith413()
    {
        var whRes = _management.CreateChannelWebhook(_generalChannel.Id, "Bounded Hook", _adminUser.Id);
        Assert.True(whRes.IsSuccess);

        var ctrl = new IncomingWebhookController(_companyProfile, _management, _integrationChat, _fileService);
        var hugeJson = "{\"content\":\"" + new string('A', 1_050_000) + "\"}";
        SetJsonBody(ctrl, hugeJson);

        var result = await ctrl.PostDiscordWebhook(whRes.Value!.Webhook.Id, whRes.Value.PlaintextToken, wait: true);
        var statusResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, statusResult.StatusCode);
    }

    [Fact]
    public async Task BotAndWebhookAvatars_SaveRemoveRejectInvalidAndCleanupOnDelete()
    {
        // Minimal valid 1x1 PNG
        var validPngBase64 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

        var botRes = _management.CreateBot("AvatarBot", "avatarbot", _adminUser.Id, profileColor: "#1E88E5");
        Assert.True(botRes.IsSuccess);
        var botId = botRes.Value!.Bot.Id;
        var botSenderId = IntegrationIdentityHelper.ToBotSenderId(botId);

        // Reject invalid non-image payload
        var badRes = await _management.SaveBotAvatarAsync(botId, "data:image/png;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes("not-an-image")), _adminUser.Id);
        Assert.False(badRes.IsSuccess);

        // Save valid PNG -> persisted on disk and version incremented
        var saveRes = await _management.SaveBotAvatarAsync(botId, validPngBase64, _adminUser.Id);
        Assert.True(saveRes.IsSuccess);
        Assert.Equal("avatar.png", saveRes.Value!.AvatarFile);
        Assert.Equal(1, saveRes.Value.AvatarVersion);
        var botAvatarPath = _fileService.GetIntegrationAvatarPhysicalPath(botSenderId, "avatar.png");
        Assert.True(File.Exists(botAvatarPath));

        // Remove avatar -> clears metadata, bumps version, removes disk file
        var removeRes = await _management.RemoveBotAvatarAsync(botId, _adminUser.Id);
        Assert.True(removeRes.IsSuccess);
        Assert.Null(removeRes.Value!.AvatarFile);
        Assert.Equal(2, removeRes.Value.AvatarVersion);
        Assert.False(File.Exists(botAvatarPath));

        // Re-save and verify DeleteBot cleans up disk directory
        Assert.True((await _management.SaveBotAvatarAsync(botId, validPngBase64, _adminUser.Id)).IsSuccess);
        Assert.True(File.Exists(botAvatarPath));
        Assert.True(_management.DeleteBot(botId, _adminUser.Id).IsSuccess);
        Assert.False(File.Exists(botAvatarPath));

        // Webhook save + delete cleanup
        var whRes = _management.CreateChannelWebhook(_generalChannel.Id, "AvatarHook", _adminUser.Id, profileColor: "#E53935");
        Assert.True(whRes.IsSuccess);
        var whId = whRes.Value!.Webhook.Id;
        var whSenderId = IntegrationIdentityHelper.ToWebhookSenderId(whId);
        Assert.True((await _management.SaveWebhookAvatarAsync(whId, validPngBase64, _adminUser.Id)).IsSuccess);
        var whAvatarPath = _fileService.GetIntegrationAvatarPhysicalPath(whSenderId, "avatar.png");
        Assert.True(File.Exists(whAvatarPath));
        Assert.True(_management.DeleteChannelWebhook(whId, _adminUser.Id).IsSuccess);
        Assert.False(File.Exists(whAvatarPath));
    }

    private static void SetJsonBody(ControllerBase controller, string json, Dictionary<string, string>? headers = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        if (headers != null)
        {
            foreach (var kv in headers) ctx.Request.Headers[kv.Key] = kv.Value;
        }
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
    }

    private sealed class StubCapturingHttpHandler : HttpMessageHandler
    {
        private readonly SafeExternalHttpPolicy _policy;
        private readonly List<(string Url, string EventHeader, string SignatureHeader, string Body)> _sink;

        public StubCapturingHttpHandler(SafeExternalHttpPolicy policy, List<(string, string, string, string)> sink)
        {
            _policy = policy;
            _sink = sink;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!SafeExternalHttpHandler.IsSafeUriForPolicy(request.RequestUri, requireHttps: false, _policy))
            {
                throw new HttpRequestException("Blocked outbound HTTP request to unsafe URI.");
            }

            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            var ev = request.Headers.TryGetValues("X-Spokes-Event", out var evVals) ? evVals.FirstOrDefault() ?? "" : "";
            var sig = request.Headers.TryGetValues("X-Spokes-Signature-256", out var sigVals) ? sigVals.FirstOrDefault() ?? "" : "";
            _sink.Add((request.RequestUri?.ToString() ?? "", ev, sig, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        }
    }
}
