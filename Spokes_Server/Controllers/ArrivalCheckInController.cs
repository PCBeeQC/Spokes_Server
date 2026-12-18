using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;

namespace Spokes_Server.Controllers;

/// <summary>
/// REST API for Zero-Tracking Safe Arrival Check-Ins.
/// Supports both web cookie sessions and native mobile Bearer token background arrival reports
/// (<see cref="Core.Security.DeviceTokenAuthHandler"/>).
/// </summary>
[ApiController]
[Route("spokesapi/arrival")]
[Authorize(Policy = AppPermissions.Chat.Use)]
public class ArrivalCheckInController : SpokesControllerBase
{
    private readonly ArrivalCheckInService _arrivalService;
    private readonly UserService _userService;

    public ArrivalCheckInController(
        ArrivalCheckInService arrivalService,
        UserService userService)
    {
        _arrivalService = arrivalService ?? throw new ArgumentNullException(nameof(arrivalService));
        _userService = userService ?? throw new ArgumentNullException(nameof(userService));
    }

    public sealed class CreateArrivalCheckInRequest
    {
        public string ChannelId { get; set; } = string.Empty;
        public string? PlaceLabel { get; set; }
        public string? Note { get; set; }
        public int? ExpiryMinutes { get; set; }
        public string? DeviceId { get; set; }
        public bool IsAutomaticMonitoringArmed { get; set; }
    }

    public sealed class ConfirmArrivalRequest
    {
        public ArrivalTriggerMethod Method { get; set; } = ArrivalTriggerMethod.Manual;
        public DateTime? ArrivedAtUtc { get; set; }
    }

    public sealed record ArrivalCheckInDto(
        string Id,
        string ChannelId,
        string MessageId,
        string SenderId,
        string? SenderDeviceId,
        string PlaceLabel,
        string? Note,
        string Status,
        string? ArrivalMethod,
        bool IsAutomaticMonitoringArmed,
        DateTime CreatedAtUtc,
        DateTime ExpiresAtUtc,
        DateTime? ArrivedAtUtc,
        DateTime? CancelledAtUtc,
        string? ArrivalReplyMessageId);

    public sealed record ActiveArrivalCheckInsResponse(
        bool Enabled,
        int DefaultExpiryMinutes,
        IReadOnlyList<ArrivalCheckInDto> CheckIns);

    public sealed record ArrivalTransitionDto(
        ArrivalCheckInDto CheckIn,
        bool AlreadyFinalized);

    [HttpGet("active")]
    public IActionResult GetActive()
    {
        var (userId, authError) = ResolveAuthorizedUserId(_userService, allowSuspended: false);
        if (authError != null) return authError;

        var active = _arrivalService.GetActiveForUser(userId)
            .Select(ToDto)
            .ToList();

        return Ok(new ActiveArrivalCheckInsResponse(
            Enabled: _arrivalService.IsFeatureEnabled(),
            DefaultExpiryMinutes: _arrivalService.GetDefaultExpiryMinutes(),
            CheckIns: active));
    }

    [HttpPost("check-ins")]
    public async Task<IActionResult> CreateCheckIn([FromBody] CreateArrivalCheckInRequest? request, CancellationToken cancellationToken)
    {
        var (userId, authError) = ResolveAuthorizedUserId(_userService, allowSuspended: false);
        if (authError != null) return authError;

        if (request == null || string.IsNullOrWhiteSpace(request.ChannelId))
        {
            return BadRequestError("ChannelId is required.", "INVALID_CHANNEL");
        }

        var deviceId = !string.IsNullOrWhiteSpace(request.DeviceId)
            ? request.DeviceId
            : Request.Headers["X-Device-Id"].FirstOrDefault();

        var result = await _arrivalService.CreateCheckInAsync(
            channelId: request.ChannelId,
            senderId: userId,
            placeLabel: request.PlaceLabel,
            note: request.Note,
            expiryMinutes: request.ExpiryMinutes,
            senderDeviceId: deviceId,
            isAutomaticMonitoringArmed: request.IsAutomaticMonitoringArmed,
            cancellationToken: cancellationToken);

        return MapFailureOrSuccess(result, checkIn => Ok(ToDto(checkIn)));
    }

    [HttpPost("check-ins/{id}/arrive")]
    public async Task<IActionResult> ConfirmArrival(
        string id,
        [FromBody] ConfirmArrivalRequest? request,
        CancellationToken cancellationToken)
    {
        var (userId, authError) = ResolveAuthorizedUserId(_userService, allowSuspended: false);
        if (authError != null) return authError;

        var result = await _arrivalService.MarkArrivedAsync(
            checkInId: id,
            actorUserId: userId,
            method: request?.Method ?? ArrivalTriggerMethod.Manual,
            arrivedAtUtc: request?.ArrivedAtUtc,
            cancellationToken: cancellationToken);

        return MapFailureOrSuccess(result, transition => Ok(new ArrivalTransitionDto(
            ToDto(transition.CheckIn),
            transition.AlreadyFinalized)));
    }

    [HttpPost("check-ins/{id}/cancel")]
    public async Task<IActionResult> CancelCheckIn(string id, CancellationToken cancellationToken)
    {
        var (userId, authError) = ResolveAuthorizedUserId(_userService, allowSuspended: false);
        if (authError != null) return authError;

        var result = await _arrivalService.CancelCheckInAsync(id, userId, cancellationToken);

        return MapFailureOrSuccess(result, transition => Ok(new ArrivalTransitionDto(
            ToDto(transition.CheckIn),
            transition.AlreadyFinalized)));
    }

    private IActionResult MapFailureOrSuccess<T>(Core.Helpers.SpokesResult<T> result, Func<T, IActionResult> onSuccess)
    {
        if (result.IsSuccess && result.Value != null)
        {
            return onSuccess(result.Value);
        }

        return result.Code switch
        {
            "NOT_FOUND" => NotFoundError(result.ErrorMessage ?? "Check-in not found.", result.Code),
            "FORBIDDEN" or "FEATURE_DISABLED" => ForbiddenError(result.ErrorMessage ?? "Operation not allowed.", result.Code),
            _ => BadRequestError(result.ErrorMessage ?? "Invalid arrival check-in request.", result.Code)
        };
    }

    private static ArrivalCheckInDto ToDto(ArrivalCheckIn item) => new(
        item.Id,
        item.ChannelId,
        item.MessageId,
        item.SenderId,
        item.SenderDeviceId,
        item.PlaceLabel,
        item.Note,
        item.Status.ToString(),
        item.ArrivalMethod?.ToString(),
        item.IsAutomaticMonitoringArmed,
        item.CreatedAtUtc,
        item.ExpiresAtUtc,
        item.ArrivedAtUtc,
        item.CancelledAtUtc,
        item.ArrivalReplyMessageId);
}
