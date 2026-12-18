using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Maintenance;

public class TempFileCleanupBackgroundServiceTests
{
    private readonly Mock<IFileService> _mockFileService;
    private readonly Mock<ILogger<TempFileCleanupBackgroundService>> _mockLogger;

    public TempFileCleanupBackgroundServiceTests()
    {
        _mockFileService = new Mock<IFileService>();
        _mockLogger = new Mock<ILogger<TempFileCleanupBackgroundService>>();
    }

    [Fact]
    public async Task ExecuteAsync_PurgesStaleTempFilesOnStartup()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var service = new TempFileCleanupBackgroundService(
            _mockFileService.Object,
            _mockLogger.Object,
            TimeSpan.FromHours(1));

        await service.StartAsync(cts.Token);
        await service.WaitForIterationAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        _mockFileService.Verify(f => f.PurgeStaleTempFiles(null), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_HandlesExceptionsGracefully()
    {
        _mockFileService.Setup(f => f.PurgeStaleTempFiles(null))
            .Throws(new InvalidOperationException("Disk error"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var service = new TempFileCleanupBackgroundService(
            _mockFileService.Object,
            _mockLogger.Object,
            TimeSpan.FromHours(1));

        await service.StartAsync(cts.Token);
        await service.WaitForIterationAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        _mockFileService.Verify(f => f.PurgeStaleTempFiles(null), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_NotifiesOnIterationCompleted()
    {
        var iterationCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var service = new TempFileCleanupBackgroundService(
            _mockFileService.Object,
            _mockLogger.Object,
            TimeSpan.FromHours(1));

        service.OnIterationCompleted += () => Interlocked.Increment(ref iterationCount);

        await service.StartAsync(cts.Token);
        await service.WaitForIterationAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        Assert.True(iterationCount >= 1);
        _mockFileService.Verify(f => f.PurgeStaleTempFiles(null), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExecuteAsync_WhenStorageMaintenanceProvided_RunsOrphanAndSessionPurge()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"Spokes_TempMaint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["DataPath"] = tempRoot , ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"})
                .Build();
            services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(config);
            services.AddLogging();
            services.AddSingleton<EncryptionService>();
            services.AddSpokesDatabase();
            services.AddSingleton(_mockFileService.Object);
            using var sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<Spokes_Server.Aggregate.Database>();

            var mockMaint = new Mock<Spokes_Server.Core.Services.Maintenance.StorageMaintenanceService>(
                db,
                config,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Spokes_Server.Core.Services.Maintenance.StorageMaintenanceService>.Instance,
                (IEnumerable<Spokes_Server.Core.Modules.IStorageMaintenanceContributor>?)null);
            mockMaint.Setup(m => m.PurgeOrphanedUploadsAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Spokes_Server.Core.Services.Maintenance.OrphanCleanupResult());
            mockMaint.Setup(m => m.PurgeOrphanedPdfsAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Spokes_Server.Core.Services.Maintenance.OrphanCleanupResult());

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var service = new TempFileCleanupBackgroundService(
                _mockFileService.Object,
                _mockLogger.Object,
                TimeSpan.FromHours(1),
                TimeProvider.System,
                mockMaint.Object,
                initialDelay: TimeSpan.Zero);

            await service.StartAsync(cts.Token);
            await service.WaitForIterationAsync(cts.Token);
            await service.StopAsync(CancellationToken.None);

            mockMaint.Verify(m => m.PurgeStaleDeviceSessions(null), Times.AtLeastOnce());
            mockMaint.Verify(m => m.PurgeOrphanedUploadsAsync(null, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
            mockMaint.Verify(m => m.PurgeOrphanedPdfsAsync(null, It.IsAny<CancellationToken>()), Times.AtLeastOnce());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_WithInitialDelay_WaitsBeforeRunningFirstSweep()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), TempFileCleanupBackgroundService.DefaultInitialDelay);

        var timeProvider = new ManualTimeProvider();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var service = new TempFileCleanupBackgroundService(
            _mockFileService.Object,
            _mockLogger.Object,
            TimeSpan.FromHours(1),
            timeProvider,
            storageMaintenance: null,
            initialDelay: TempFileCleanupBackgroundService.DefaultInitialDelay);

        await service.StartAsync(cts.Token);
        await timeProvider.WaitForPendingTimerAsync(cts.Token);

        // Before 5 minutes elapse, no purge should run
        timeProvider.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        await Task.Delay(25, cts.Token);
        Assert.Equal(0, service.CompletedIterations);
        _mockFileService.Verify(f => f.PurgeStaleTempFiles(null), Times.Never());

        // Advancing past 5 minutes triggers the first cleanup iteration
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await service.WaitForIterationAsync(cts.Token);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, service.CompletedIterations);
        _mockFileService.Verify(f => f.PurgeStaleTempFiles(null), Times.Once());
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync) return _now;
        }

        public Task WaitForPendingTimerAsync(CancellationToken cancellationToken) =>
            _timerCreated.Task.WaitAsync(cancellationToken);

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;
            lock (_sync)
            {
                _now += delta;
                due = [];
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueAt <= _now)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, GetUtcNow() + dueTime);
            lock (_sync)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _timers.Add(timer);
                }
            }
            _timerCreated.TrySetResult();
            return timer;
        }

        private void Remove(ManualTimer timer)
        {
            lock (_sync) _timers.Remove(timer);
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private bool _disposed;

            public DateTimeOffset DueAt { get; private set; }

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset dueAt)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                DueAt = dueAt;
            }

            public void Fire()
            {
                if (!_disposed)
                {
                    _callback(_state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;
                DueAt = _owner.GetUtcNow() + dueTime;
                return true;
            }

            public void Dispose()
            {
                _disposed = true;
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
