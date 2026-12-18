using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Spokes_Server.Core.Services.Communication.Voice;

/// <summary>
/// Background supervisor that periodically closes idle standalone meetings past their
/// <c>AutoCloseWhenEmptyMinutes</c> window and purges expired external guest sessions.
/// </summary>
public sealed class MeetingCleanupBackgroundService : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(60);
    private readonly MeetingService _meetingService;
    private readonly ILogger<MeetingCleanupBackgroundService>? _logger;

    public MeetingCleanupBackgroundService(
        MeetingService meetingService,
        ILogger<MeetingCleanupBackgroundService>? logger = null)
    {
        _meetingService = meetingService ?? throw new ArgumentNullException(nameof(meetingService));
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await _meetingService.RunIdleAndExpiryCleanupAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning(ex, "[MeetingCleanup] Periodic meeting cleanup failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
