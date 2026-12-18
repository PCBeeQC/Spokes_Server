using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Helpers;

public sealed record AlbumUploaderInfo(
    string DisplayName,
    string Initials,
    string ColorHex,
    string? AvatarUrl,
    bool IsGuest,
    bool IsCurrentUser);

/// <summary>
/// Single source of truth for resolving uploader display names, initials, avatar URLs,
/// and accent colors across Member Event Albums, External Guest Albums, Albums.razor,
/// and MediaViewerDialog. Never emits internal member avatar URLs when <c>includeMemberAvatarUrl</c> is false.
/// </summary>
public static class AlbumUploaderDisplayHelper
{
    private static readonly string[] GuestPalette =
    [
        "#7E6FFF", "#00897B", "#E65100", "#3949AB", "#C2185B",
        "#0277BD", "#2E7D32", "#6A1B9A", "#AD1457", "#00838F"
    ];

    public static bool HasMultipleDistinctUploaders(IEnumerable<AlbumMedia>? mediaItems)
    {
        if (mediaItems == null) return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mediaItems)
        {
            if (m == null) continue;
            string? key = null;
            if (m.IsGuestUpload)
            {
                key = !string.IsNullOrWhiteSpace(m.AddedByGuestSessionId)
                    ? $"guest:{m.AddedByGuestSessionId}"
                    : (!string.IsNullOrWhiteSpace(m.AddedByGuestName) ? $"guestname:{m.AddedByGuestName.Trim()}" : "guest:anon");
            }
            else if (!string.IsNullOrWhiteSpace(m.AddedByUserId))
            {
                key = $"user:{m.AddedByUserId}";
            }

            if (key != null && seen.Add(key) && seen.Count >= 2)
            {
                return true;
            }
        }
        return false;
    }

    public static AlbumUploaderInfo? Resolve(
        AlbumMedia? media,
        Employee? currentMember,
        string? currentGuestSessionId,
        Func<string, Employee?> resolveDiscoverableEmployee,
        bool includeMemberAvatarUrl,
        string youLabel,
        string guestLabel,
        string? hiddenMemberFallbackLabel = null,
        Func<string, bool>? employeeExists = null)
    {
        if (media == null) return null;

        if (media.IsGuestUpload)
        {
            bool isSelfGuest = !string.IsNullOrWhiteSpace(currentGuestSessionId) &&
                               string.Equals(media.AddedByGuestSessionId, currentGuestSessionId, StringComparison.Ordinal);
            var cleanName = media.AddedByGuestName?.Trim();
            string displayName;
            if (isSelfGuest)
            {
                displayName = youLabel;
            }
            else if (!string.IsNullOrWhiteSpace(cleanName))
            {
                // Include "(Guest)" only for authenticated member views where distinguishing guests from server members adds clarity
                displayName = includeMemberAvatarUrl ? $"{cleanName} ({guestLabel})" : cleanName;
            }
            else
            {
                displayName = guestLabel;
            }

            var seed = !string.IsNullOrWhiteSpace(cleanName) ? cleanName : (media.AddedByGuestSessionId ?? "guest");
            var initialsSource = !string.IsNullOrWhiteSpace(cleanName) ? cleanName : (isSelfGuest ? youLabel : guestLabel);
            return new AlbumUploaderInfo(
                DisplayName: displayName,
                Initials: ComputeInitials(initialsSource),
                ColorHex: PickDeterministicColor(seed),
                AvatarUrl: null,
                IsGuest: true,
                IsCurrentUser: isSelfGuest);
        }

        if (!string.IsNullOrWhiteSpace(media.AddedByUserId))
        {
            bool isSelfMember = currentMember != null &&
                                string.Equals(media.AddedByUserId, currentMember.Id, StringComparison.Ordinal);
            if (isSelfMember)
            {
                return BuildMemberInfo(currentMember!, youLabel, includeMemberAvatarUrl, isCurrentUser: true);
            }

            var emp = resolveDiscoverableEmployee(media.AddedByUserId);
            if (emp != null)
            {
                return BuildMemberInfo(emp, emp.FullName, includeMemberAvatarUrl, isCurrentUser: false);
            }

            if (!string.IsNullOrWhiteSpace(hiddenMemberFallbackLabel) &&
                (employeeExists == null || employeeExists(media.AddedByUserId)))
            {
                return new AlbumUploaderInfo(
                    DisplayName: hiddenMemberFallbackLabel,
                    Initials: ComputeInitials(hiddenMemberFallbackLabel),
                    ColorHex: PickDeterministicColor(media.AddedByUserId),
                    AvatarUrl: null,
                    IsGuest: false,
                    IsCurrentUser: false);
            }
        }

        return null;
    }

    private static AlbumUploaderInfo BuildMemberInfo(Employee emp, string displayName, bool includeMemberAvatarUrl, bool isCurrentUser)
    {
        var color = HexColorHelper.NormalizeOrDefault(emp.ProfileColor, "#7E6FFF");
        var initials = !string.IsNullOrWhiteSpace(emp.Initials)
            ? emp.Initials.Trim()
            : ComputeInitials(emp.FullName);
        var avatarUrl = includeMemberAvatarUrl && emp.HasCustomAvatar
            ? $"/spokesapi/Media/Avatar/{emp.Id}?v={emp.AvatarVersion}"
            : null;
        return new AlbumUploaderInfo(
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? emp.Email : displayName,
            Initials: initials,
            ColorHex: color,
            AvatarUrl: avatarUrl,
            IsGuest: false,
            IsCurrentUser: isCurrentUser);
    }

    public static string ComputeInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
        }
        return char.ToUpperInvariant(parts[0][0]).ToString();
    }

    private static string PickDeterministicColor(string seed)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (var ch in seed)
            {
                hash ^= ch;
                hash *= 16777619;
            }
            return GuestPalette[hash % (uint)GuestPalette.Length];
        }
    }
}
