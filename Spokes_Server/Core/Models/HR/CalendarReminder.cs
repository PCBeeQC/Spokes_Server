using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Localization;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Models.HR;

public enum CalendarReminderUnit
{
    Minutes = 0,
    Hours = 1,
    Days = 2,
    Weeks = 3
}

public class CalendarReminder
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public int Value { get; set; } = 10;
    public CalendarReminderUnit Unit { get; set; } = CalendarReminderUnit.Minutes;

    /// <summary>
    /// Computes the offset as a TimeSpan.
    /// </summary>
    public TimeSpan ToTimeSpan()
    {
        var val = Math.Max(0, Value);
        return Unit switch
        {
            CalendarReminderUnit.Minutes => TimeSpan.FromMinutes(val),
            CalendarReminderUnit.Hours => TimeSpan.FromHours(val),
            CalendarReminderUnit.Days => TimeSpan.FromDays(val),
            CalendarReminderUnit.Weeks => TimeSpan.FromDays(val * 7),
            _ => TimeSpan.FromMinutes(val)
        };
    }

    /// <summary>
    /// Formats human-readable duration (e.g., "10 minutes", "1 hour", "1 day").
    /// </summary>
    public string ToDurationString() => ToDurationString(null);

    /// <summary>
    /// Formats localized human-readable duration.
    /// </summary>
    public string ToDurationString(IStringLocalizer<AppResources>? _loc)
    {
        return $"{Value} {FormatUnitDisplay(Unit, Value, includeBefore: false, _loc: _loc)}";
    }

    /// <summary>
    /// Formats human-readable summary of reminder (e.g., "10 minutes before").
    /// </summary>
    public string ToDisplayString() => ToDisplayString(null);

    /// <summary>
    /// Formats localized human-readable summary of reminder.
    /// </summary>
    public string ToDisplayString(IStringLocalizer<AppResources>? _loc)
    {
        return $"{Value} {FormatUnitDisplay(Unit, Value, includeBefore: true, _loc: _loc)}";
    }

    /// <summary>
    /// Formats the reminder unit with proper singular/plural grammar, optionally including the "before" preposition.
    /// E.g. "Minutes before", "Hour before", "minutes", "day".
    /// </summary>
    public static string FormatUnitDisplay(CalendarReminderUnit unit, int value, bool includeBefore = true, bool capitalize = false, IStringLocalizer<AppResources>? _loc = null)
    {
        var unitKey = unit switch
        {
            CalendarReminderUnit.Minutes => value == 1 ? (capitalize ? "Minute" : "minute") : (capitalize ? "Minutes" : "minutes"),
            CalendarReminderUnit.Hours => value == 1 ? (capitalize ? "Hour" : "hour") : (capitalize ? "Hours" : "hours"),
            CalendarReminderUnit.Days => value == 1 ? (capitalize ? "Day" : "day") : (capitalize ? "Days" : "days"),
            CalendarReminderUnit.Weeks => value == 1 ? (capitalize ? "Week" : "week") : (capitalize ? "Weeks" : "weeks"),
            _ => capitalize ? "Minutes" : "minutes"
        };
        var localizedUnit = unit switch
        {
            CalendarReminderUnit.Minutes => value == 1
                ? _loc?["Minute"].Value ?? unitKey
                : _loc?["Minutes"].Value ?? unitKey,
            CalendarReminderUnit.Hours => value == 1
                ? _loc?["Hour"].Value ?? unitKey
                : _loc?["Hours"].Value ?? unitKey,
            CalendarReminderUnit.Days => value == 1
                ? _loc?["Day"].Value ?? unitKey
                : _loc?["Days"].Value ?? unitKey,
            CalendarReminderUnit.Weeks => value == 1
                ? _loc?["Week"].Value ?? unitKey
                : _loc?["Weeks"].Value ?? unitKey,
            _ => unitKey
        };
        if (_loc != null && !capitalize)
        {
            localizedUnit = localizedUnit.ToLower(CultureInfo.CurrentUICulture);
        }
        return includeBefore
            ? string.Format(_loc?["{0} before"].Value ?? "{0} before", localizedUnit)
            : localizedUnit;
    }

    public CalendarReminder Clone()
    {
        return new CalendarReminder
        {
            Id = Id,
            Value = Value,
            Unit = Unit
        };
    }
}

public class CalendarUserReminderPreference
{
    /// <summary>
    /// If true, mutes all notifications (both shared and personal) for this event.
    /// </summary>
    public bool IsMuted { get; set; }

    /// <summary>
    /// Controls whether the user receives shared event-level broadcast reminders. Default is true.
    /// </summary>
    public bool ReceiveEventReminders { get; set; } = true;

    /// <summary>
    /// Personal reminders configured exclusively for this user (never broadcast to others).
    /// </summary>
    public List<CalendarReminder> PersonalReminders { get; set; } = [];

    public CalendarUserReminderPreference Clone()
    {
        return new CalendarUserReminderPreference
        {
            IsMuted = IsMuted,
            ReceiveEventReminders = ReceiveEventReminders,
            PersonalReminders = PersonalReminders?.ConvertAll(r => r.Clone()) ?? []
        };
    }
}
