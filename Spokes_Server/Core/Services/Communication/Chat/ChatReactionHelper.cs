namespace Spokes_Server.Core.Services.Communication.Chat;

using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Models.HR;

public sealed record ChatReactionGroup(string Emoji, IReadOnlyList<string> UserIds, bool HasReacted)
{
    public int Count => UserIds.Count;
}

/// <summary>
/// Single source of truth for parsing, grouping, tab-selecting, and resolving reactors
/// from serialized <c>emoji:userId</c> chat reaction entries.
/// </summary>
public static class ChatReactionHelper
{
    public static bool TryParseReactionEntry(string? raw, out string emoji, out string userId)
    {
        emoji = string.Empty;
        userId = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        int separatorIndex = raw.LastIndexOf(':');
        if (separatorIndex <= 0 || separatorIndex >= raw.Length - 1)
        {
            return false;
        }

        var parsedEmoji = raw[..separatorIndex];
        var parsedUserId = raw[(separatorIndex + 1)..];
        if (string.IsNullOrWhiteSpace(parsedEmoji) || string.IsNullOrWhiteSpace(parsedUserId))
        {
            return false;
        }

        emoji = parsedEmoji;
        userId = parsedUserId;
        return true;
    }

    public static IReadOnlyList<ChatReactionGroup> BuildGroups(
        IEnumerable<string>? reactions,
        string? currentUserId = null)
    {
        if (reactions == null)
        {
            return Array.Empty<ChatReactionGroup>();
        }

        var orderedEmojis = new List<string>();
        var userIdsByEmoji = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seenByEmoji = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var raw in reactions)
        {
            if (!TryParseReactionEntry(raw, out var emoji, out var userId))
            {
                continue;
            }

            if (!userIdsByEmoji.TryGetValue(emoji, out var userIds))
            {
                userIds = new List<string>();
                userIdsByEmoji[emoji] = userIds;
                seenByEmoji[emoji] = new HashSet<string>(StringComparer.Ordinal);
                orderedEmojis.Add(emoji);
            }

            if (seenByEmoji[emoji].Add(userId))
            {
                userIds.Add(userId);
            }
        }

        if (orderedEmojis.Count == 0)
        {
            return Array.Empty<ChatReactionGroup>();
        }

        var result = new List<ChatReactionGroup>(orderedEmojis.Count);
        foreach (var emoji in orderedEmojis)
        {
            var userIds = userIdsByEmoji[emoji];
            bool hasReacted = !string.IsNullOrEmpty(currentUserId) && seenByEmoji[emoji].Contains(currentUserId);
            result.Add(new ChatReactionGroup(emoji, userIds, hasReacted));
        }

        return result;
    }

    public static string? ResolveInitialEmoji(
        IReadOnlyList<ChatReactionGroup>? groups,
        string? requestedEmoji)
    {
        if (groups == null || groups.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(requestedEmoji))
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (string.Equals(groups[i].Emoji, requestedEmoji, StringComparison.Ordinal))
                {
                    return groups[i].Emoji;
                }
            }
        }

        return groups[0].Emoji;
    }

    public static List<Employee> ResolveReactors(
        IReadOnlyList<string>? userIds,
        IReadOnlyList<Employee>? employees,
        string unknownUserLabel)
    {
        if (userIds == null || userIds.Count == 0)
        {
            return [];
        }

        Dictionary<string, Employee>? lookup = null;
        if (employees != null && employees.Count > 0)
        {
            lookup = new Dictionary<string, Employee>(employees.Count, StringComparer.Ordinal);
            foreach (var employee in employees)
            {
                if (!string.IsNullOrEmpty(employee.Id))
                {
                    lookup.TryAdd(employee.Id, employee);
                }
            }
        }

        var fallbackName = string.IsNullOrWhiteSpace(unknownUserLabel) ? "Unknown User" : unknownUserLabel;
        var resolved = new List<Employee>(userIds.Count);
        foreach (var userId in userIds)
        {
            if (lookup != null && lookup.TryGetValue(userId, out var emp))
            {
                resolved.Add(emp);
            }
            else
            {
                resolved.Add(new Employee
                {
                    Id = userId,
                    FirstName = fallbackName,
                    LastName = string.Empty
                });
            }
        }

        return resolved
            .OrderBy(e => e.FullName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
