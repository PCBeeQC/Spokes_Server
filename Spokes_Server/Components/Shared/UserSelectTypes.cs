using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Components.Shared;

/// <summary>
/// Controls whether <see cref="UserSelect"/> and <see cref="EmployeeChip"/> display
/// a user's name, email address, or both. Email output is always gated by
/// <see cref="Spokes_Server.Core.Services.Security.IUserPrivacyService.CanViewUserEmail"/>.
/// </summary>
public enum UserSelectDisplayMode
{
    NameOnly = 0,
    NameAndEmail = 1,
    EmailOnly = 2
}

/// <summary>
/// Pure display-formatting helpers shared by <see cref="UserSelect"/> and <see cref="EmployeeChip"/>.
/// </summary>
public static class UserSelectDisplayHelper
{
    public static (string Primary, string? Secondary) GetDisplayLines(
        Employee? user,
        UserSelectDisplayMode displayMode,
        bool canViewEmail,
        string? subtitle = null)
    {
        if (user == null)
        {
            return (string.Empty, null);
        }

        var fullName = user.FullName?.Trim() ?? string.Empty;
        var visibleEmail = canViewEmail && !string.IsNullOrWhiteSpace(user.Email)
            ? user.Email.Trim()
            : null;
        var cleanSubtitle = !string.IsNullOrWhiteSpace(subtitle) ? subtitle.Trim() : null;

        switch (displayMode)
        {
            case UserSelectDisplayMode.EmailOnly:
                if (visibleEmail != null)
                {
                    return (visibleEmail, cleanSubtitle);
                }
                return (!string.IsNullOrEmpty(fullName) ? fullName : user.Id, cleanSubtitle);

            case UserSelectDisplayMode.NameAndEmail:
            {
                var primary = !string.IsNullOrEmpty(fullName) ? fullName : (visibleEmail ?? user.Id);
                var showEmailSecondary = visibleEmail != null &&
                                         !string.Equals(visibleEmail, primary, StringComparison.OrdinalIgnoreCase);

                string? secondary = (showEmailSecondary, cleanSubtitle != null) switch
                {
                    (true, true) => $"{visibleEmail} · {cleanSubtitle}",
                    (true, false) => visibleEmail,
                    (false, true) => cleanSubtitle,
                    _ => null
                };
                return (primary, secondary);
            }

            case UserSelectDisplayMode.NameOnly:
            default:
                return (!string.IsNullOrEmpty(fullName) ? fullName : (visibleEmail ?? user.Id), cleanSubtitle);
        }
    }

    public static string GetSingleLineText(
        Employee? user,
        UserSelectDisplayMode displayMode,
        bool canViewEmail)
    {
        if (user == null)
        {
            return string.Empty;
        }

        var fullName = user.FullName?.Trim() ?? string.Empty;
        var visibleEmail = canViewEmail && !string.IsNullOrWhiteSpace(user.Email)
            ? user.Email.Trim()
            : null;

        return displayMode switch
        {
            UserSelectDisplayMode.EmailOnly => visibleEmail ?? (!string.IsNullOrEmpty(fullName) ? fullName : user.Id),
            UserSelectDisplayMode.NameAndEmail => visibleEmail != null &&
                                                  !string.IsNullOrEmpty(fullName) &&
                                                  !string.Equals(visibleEmail, fullName, StringComparison.OrdinalIgnoreCase)
                ? $"{fullName} ({visibleEmail})"
                : (!string.IsNullOrEmpty(fullName) ? fullName : (visibleEmail ?? user.Id)),
            _ => !string.IsNullOrEmpty(fullName) ? fullName : (visibleEmail ?? user.Id)
        };
    }
}
