using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Periodically marks stale "On the way" arrival check-ins as <see cref="Core.Models.Communication.ArrivalCheckInStatus.Expired"/>
/// once past their <c>ExpiresAtUtc</c> deadline so cards never remain active indefinitely.
/// </summary>
public sealed class ArrivalCheckInExpirationBackgroundService : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    private readonly ArrivalCheckInService _arrivalService;
    private readonly ILogger<ArrivalCheckInExpirationBackgroundService>? _logger;

    public ArrivalCheckInExpirationBackgroundService(
        ArrivalCheckInService arrivalService,
        ILogger<ArrivalCheckInExpirationBackgroundService>? logger = null)
    {
        _arrivalService = arrivalService ?? throw new ArgumentNullException(nameof(arrivalService));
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
                    await _arrivalService.ExpireStaleCheckInsAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning(ex, "[ArrivalCheckIn] Periodic stale check-in expiration failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
