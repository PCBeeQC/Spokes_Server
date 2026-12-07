using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Localization;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Services.HR.Calendar;

/// <summary>
/// Scoped service providing real-time calendar alert notifications within a user session.
/// Plays notification audio and delegates presentation of alerts to IUiNotificationPresenter.
/// </summary>
public class CalendarNotificationService : IAsyncDisposable
{
    private readonly ISoundService _soundService;
    private readonly IUiNotificationPresenter _presenter;
    private readonly CalendarReminderStateService _reminderState;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly UserCircuitContext? _circuitContext;
    private readonly PresenceStateService? _presenceState;
    private readonly IWebPushService? _webPush;
    private readonly EmployeeRepository? _employeeRepo;
    private readonly IStringLocalizer<AppResources>? _loc;
    private string? _currentUserId;

    public CalendarNotificationService(
        IUiNotificationPresenter presenter,
        ISoundService soundService,
        CalendarReminderStateService reminderState,
        CompanyProfileRepository companyProfile,
        UserCircuitContext? circuitContext = null,
        PresenceStateService? presenceState = null,
        IWebPushService? webPush = null,
        EmployeeRepository? employeeRepo = null,
        IStringLocalizer<AppResources>? loc = null)
    {
        _presenter = presenter ?? NullUiNotificationPresenter.Instance;
        _soundService = soundService;
        _reminderState = reminderState;
        _companyProfile = companyProfile;
        _circuitContext = circuitContext;
        _presenceState = presenceState;
        _webPush = webPush;
        _employeeRepo = employeeRepo;
        _loc = loc;
    }

    private bool ShouldDisplayInAppNotification()
    {
        if (_circuitContext == null) return true;

        // When web push is available on the server but unconfigured, never suppress in-app notifications
        // because no background push notification will ever be delivered.
        if (_webPush != null && !_webPush.IsConfigured)
        {
            return true;
        }

        return _circuitContext.ShouldDisplayInAppNotification(_presenceState);
    }

    private bool IsCurrentUserCalendarEligible(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;
        if (_employeeRepo == null) return true;

        var employee = _employeeRepo.GetById(userId);
        return CalendarService.HasCalendarViewAccess(employee)
            || CalendarService.HasCalendarAdminOverride(employee);
    }

    public Task InitializeAsync(string userId)
    {
        if (!IsCurrentUserCalendarEligible(userId))
        {
            _reminderState.OnReminderTriggered -= HandleReminderTriggered;
            _currentUserId = null;
            return Task.CompletedTask;
        }

        if (string.Equals(_currentUserId, userId, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        if (_currentUserId != null)
        {
            _reminderState.OnReminderTriggered -= HandleReminderTriggered;
        }

        _currentUserId = userId;
        _reminderState.OnReminderTriggered += HandleReminderTriggered;

        return Task.CompletedTask;
    }

    private void HandleReminderTriggered(string userId, CalendarEvent evt, CalendarReminder reminder)
    {
        if (string.IsNullOrEmpty(_currentUserId) || !string.Equals(userId, _currentUserId, StringComparison.OrdinalIgnoreCase))
            return;

        if (!IsCurrentUserCalendarEligible(_currentUserId))
        {
            _reminderState.OnReminderTriggered -= HandleReminderTriggered;
            _currentUserId = null;
            return;
        }

        if (!ShouldDisplayInAppNotification())
            return;

        try
        {
            // 1. Play the calendar notification sound using the recipient user's configured sound choice
            var soundChoice = _employeeRepo?.GetById(userId)?.GetNotificationSound(NotificationCategories.Calendar);
            _ = _soundService.PlayNotificationSoundAsync(NotificationCategories.Calendar, soundChoice);

            // 2. Format timing description and branding
            var timeDesc = FormatTimeDescription(evt, reminder, _loc);
            var profile = _companyProfile.Get();
            var serverName = profile?.CompanyName ?? "Spokes";
            var serverIconUrl = !string.IsNullOrEmpty(profile?.IconBase64) || !string.IsNullOrEmpty(profile?.LogoBase64)
                ? $"/spokesapi/Media/Icon?v={profile?.IconVersion ?? 1}"
                : null;

            // 3. Show alert snackbar
            _presenter.ShowCalendarNotification(new CalendarNotificationModel(
                string.IsNullOrWhiteSpace(evt.Title) ? (_loc?["Untitled Event"].Value ?? "Untitled Event") : evt.Title,
                timeDesc,
                evt.Location ?? "",
                evt.Id,
                serverName,
                serverIconUrl));
        }
        catch
        {
            // Safeguard against any unexpected exception so the reminder dispatch loop continues
        }
    }

    public static string FormatTimeDescription(CalendarEvent evt, CalendarReminder reminder, IStringLocalizer<AppResources>? _loc = null)
    {
        var timeSpanStr = evt.IsAllDay ? (_loc?["All Day"].Value ?? "All Day") : $"{evt.Start:t} – {evt.End:t}";
        if (reminder.Value == 0)
        {
            return evt.IsAllDay
                ? (_loc?["Today (All Day)"].Value ?? "Today (All Day)")
                : string.Format(_loc?["Starts now ({0})"].Value ?? "Starts now ({0})", timeSpanStr);
        }

        var reminderDisplay = reminder.ToDurationString(_loc);
        if (evt.IsAllDay)
        {
            return string.Format(_loc?["Starts in {0} ({1})"].Value ?? "Starts in {0} ({1})", reminderDisplay, evt.Start.ToString("MMM d"));
        }

        return string.Format(_loc?["Starts in {0} ({1})"].Value ?? "Starts in {0} ({1})", reminderDisplay, timeSpanStr);
    }

    public ValueTask DisposeAsync()
    {
        _reminderState.OnReminderTriggered -= HandleReminderTriggered;
        _currentUserId = null;
        return ValueTask.CompletedTask;
    }
}
