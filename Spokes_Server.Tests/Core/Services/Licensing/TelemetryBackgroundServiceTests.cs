using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Services.Licensing;

namespace Spokes_Server.Tests.Core.Services.Licensing;

public class TelemetryBackgroundServiceTests : TestDataTestBase
{
        private readonly ServiceProvider _serviceProvider;
        private readonly Database _db;
        private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
        private readonly Mock<ILogger<TelemetryBackgroundService>> _mockLogger;

        public TelemetryBackgroundServiceTests()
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

            _mockHttpClientFactory = new Mock<IHttpClientFactory>();
            _mockLogger = new Mock<ILogger<TelemetryBackgroundService>>();
        }

        public override void Dispose()
        {
            _serviceProvider.Dispose();
            base.Dispose();
        }

        public class TestableTelemetryBackgroundService : TelemetryBackgroundService
        {
            public bool SkipInitialDelay { get; set; } = false;

            public TestableTelemetryBackgroundService(
                CoreContext core,
                HrContext hr,
                IHttpClientFactory clientFactory,
                ILogger<TelemetryBackgroundService> logger,
                IOptions<SpokesOptions>? options = null)
                : base(core, hr, clientFactory, logger, options) { }

            protected override Task WaitInitialDelayAsync(CancellationToken stoppingToken) =>
                SkipInitialDelay ? Task.CompletedTask : base.WaitInitialDelayAsync(stoppingToken);

            public Task RunExecuteAsync(CancellationToken token) => ExecuteAsync(token);
        }

        #region Execution and Cancellation Tests

        [Theory]
        [InlineData("https://custom-relay.example.com/api/relay-telemetry", "https://custom-relay.example.com/api/relay-telemetry")]
        [InlineData(null, "https://push.spokes.sh/api/relay-telemetry")]
        public async Task ExecuteAsync_WhenEnabled_SendsRequestToResolvedTelemetryRelayUrl(string? configuredRelayUrl, string expectedUri)
        {
            var profile = _db.CoreContext.CompanyProfile.GetOrCreate();
            profile.SendUsageStatistics = true;
            _db.CoreContext.CompanyProfile.Save(profile);

            HttpRequestMessage? capturedRequest = null;
            var handlerMock = new Mock<HttpMessageHandler>();
            handlerMock
                .Protected()
                .Setup<Task<HttpResponseMessage>>(
                    "SendAsync",
                    ItExpr.IsAny<HttpRequestMessage>(),
                    ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedRequest = req)
                .ReturnsAsync(new HttpResponseMessage(System.Net.HttpStatusCode.OK));

            var httpClient = new HttpClient(handlerMock.Object);
            _mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

            IOptions<SpokesOptions>? options = configuredRelayUrl != null
                ? Options.Create(new SpokesOptions { TelemetryRelayUrl = configuredRelayUrl })
                : null;

            var service = new TestableTelemetryBackgroundService(
                _db.CoreContext,
                _db.HrContext,
                _mockHttpClientFactory.Object,
                _mockLogger.Object,
                options)
            {
                SkipInitialDelay = true
            };

            using var cts = new CancellationTokenSource();
            var runTask = service.RunExecuteAsync(cts.Token);

            var timeout = DateTime.UtcNow.AddSeconds(3);
            while (capturedRequest == null && DateTime.UtcNow < timeout)
            {
                await Task.Delay(20);
            }
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

            Assert.NotNull(capturedRequest);
            Assert.Equal(new Uri(expectedUri), capturedRequest.RequestUri);
            if (configuredRelayUrl == null)
            {
                Assert.Equal(new Uri(SpokesConstants.TelemetryRelayUrl), capturedRequest.RequestUri);
            }
        }

        #endregion
    }
