using System.Text;
using Spokes_Server.Core.Data.Repositories.HR;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Per-user recent emoji and GIF selections, as returned to the client-side emoji picker.
/// </summary>
public sealed record ChatPickerRecents(IReadOnlyList<string> Emojis, IReadOnlyList<string> Gifs);

public enum ChatPickerRecordOutcome
{
    Recorded,
    Invalid,
    UserNotFound,
    Forbidden
}

/// <summary>
/// Single owner of the per-user emoji picker preferences (<c>Employee.RecentEmojis</c> /
/// <c>Employee.RecentGifs</c>). Recents are private per-user state: changes are persisted
/// immediately via <see cref="EmployeeRepository.SaveWithoutNotify"/> (avoiding unrelated
/// <c>MainLayout</c>/<c>NavMenu</c>/access-topology re-renders) and surfaced only through the
/// user-scoped <see cref="ChatStateService.RecentEmojisChanged"/> event, never as a server-wide
/// profile broadcast.
/// </summary>
public class ChatPickerPreferencesService
{
    public const int MaxRecentEmojis = 27;
    public const int MaxRecentGifs = 20;
    public const int MaxEmojiLength = 32;
    public const int MaxGifUrlLength = 2048;

    private readonly EmployeeRepository _employees;
    private readonly ChatStateService _chatState;
    private readonly object _gate = new();

    public ChatPickerPreferencesService(EmployeeRepository employees, ChatStateService chatState)
    {
        _employees = employees ?? throw new ArgumentNullException(nameof(employees));
        _chatState = chatState ?? throw new ArgumentNullException(nameof(chatState));
    }

    public ChatPickerRecents? GetRecents(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        var employee = _employees.GetById(userId);
        if (employee == null) return null;

        lock (_gate)
        {
            return new ChatPickerRecents(employee.RecentEmojis.ToList(), employee.RecentGifs.ToList());
        }
    }

    public ChatPickerRecordOutcome RecordEmoji(string userId, string? emoji)
    {
        if (!IsValidEmoji(emoji)) return ChatPickerRecordOutcome.Invalid;
        var employee = string.IsNullOrWhiteSpace(userId) ? null : _employees.GetById(userId);
        if (employee == null) return ChatPickerRecordOutcome.UserNotFound;
        if (!employee.IsActiveUnsuspended) return ChatPickerRecordOutcome.Forbidden;

        List<string> updated;
        lock (_gate)
        {
            updated = PromoteRecent(employee.RecentEmojis, emoji!, MaxRecentEmojis);
            employee.RecentEmojis = updated;
            _employees.SaveWithoutNotify(employee);
        }

        _chatState.NotifyRecentEmojisChanged(employee.Id, updated.ToList());
        return ChatPickerRecordOutcome.Recorded;
    }

    public ChatPickerRecordOutcome RecordGif(string userId, string? url)
    {
        if (!IsValidGifUrl(url)) return ChatPickerRecordOutcome.Invalid;
        var employee = string.IsNullOrWhiteSpace(userId) ? null : _employees.GetById(userId);
        if (employee == null) return ChatPickerRecordOutcome.UserNotFound;
        if (!employee.IsActiveUnsuspended) return ChatPickerRecordOutcome.Forbidden;

        lock (_gate)
        {
            employee.RecentGifs = PromoteRecent(employee.RecentGifs, url!, MaxRecentGifs);
            _employees.SaveWithoutNotify(employee);
        }

        return ChatPickerRecordOutcome.Recorded;
    }

    /// <summary>
    /// Accepts a single emoji glyph or sequence (ZWJ, keycap, flag and tag sequences included):
    /// short, free of whitespace, control characters, markup and ASCII letters, and containing at
    /// least one non-ASCII code point so plain words can never be stored as "emoji".
    /// </summary>
    public static bool IsValidEmoji(string? emoji)
    {
        if (string.IsNullOrEmpty(emoji) || emoji.Length > MaxEmojiLength) return false;

        bool hasNonAscii = false;
        foreach (var rune in emoji.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) return false;
            if (rune.Value is '<' or '>' or '&' or '"' or '\'' or '`') return false;
            if (rune.Value > 0x7F) hasNonAscii = true;
            else if (Rune.IsLetter(rune)) return false;
        }

        return hasNonAscii;
    }

    public static bool IsValidGifUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxGifUrlLength) return false;
        if (url.Any(char.IsWhiteSpace)) return false;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               !string.IsNullOrEmpty(uri.Host);
    }

    private static List<string> PromoteRecent(IEnumerable<string>? existing, string value, int max)
    {
        var list = new List<string>(max) { value };
        foreach (var item in existing ?? [])
        {
            if (list.Count >= max) break;
            if (!string.Equals(item, value, StringComparison.Ordinal))
            {
                list.Add(item);
            }
        }
        return list;
    }
}
