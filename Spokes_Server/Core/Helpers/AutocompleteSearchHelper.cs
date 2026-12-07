using System.Globalization;

namespace Spokes_Server.Core.Helpers;

/// <summary>
/// Represents a bounded search page returned by autocomplete helpers, preserving the total number of matches
/// so the UI can show an accurate "Showing first X of Y" hint when results exceed the render cap.
/// </summary>
public sealed record AutocompleteSearchPage<T>(IReadOnlyList<T> Items, int TotalCount)
{
    public static AutocompleteSearchPage<T> Empty { get; } = new([], 0);
}

/// <summary>
/// Canonical accent-insensitive, multi-token, relevance-ranked search helper powering
/// <see cref="Spokes_Server.Components.Shared.SpokesAutocomplete{T}"/> and
/// <see cref="Spokes_Server.Components.Shared.SpokesMultiSelectFilter{TKey, TItem}"/>.
/// </summary>
public static class AutocompleteSearchHelper
{
    public const int DefaultMaxItems = 50;

    private static readonly CompareInfo InvariantCompare = CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions MatchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public static AutocompleteSearchPage<T> Search<T>(
        IEnumerable<T>? source,
        string? query,
        Func<T, string?> primaryTextSelector,
        Func<T, IEnumerable<string?>>? secondaryTextSelectors = null,
        int maxItems = DefaultMaxItems,
        bool preserveInputOrderOnEmptyQuery = false,
        CancellationToken cancellationToken = default)
    {
        if (source == null)
        {
            return AutocompleteSearchPage<T>.Empty;
        }

        ArgumentNullException.ThrowIfNull(primaryTextSelector);

        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            var all = new List<(T Item, string Primary)>();
            foreach (var item in source)
            {
                cancellationToken.ThrowIfCancellationRequested();
                all.Add((item, primaryTextSelector(item) ?? string.Empty));
            }

            if (!preserveInputOrderOnEmptyQuery)
            {
                all.Sort((a, b) => InvariantCompare.Compare(a.Primary, b.Primary, MatchOptions));
            }

            int total = all.Count;
            if (maxItems > 0 && total > maxItems)
            {
                var sliced = new List<T>(maxItems);
                for (int i = 0; i < maxItems; i++)
                {
                    sliced.Add(all[i].Item);
                }
                return new AutocompleteSearchPage<T>(sliced, total);
            }

            var full = new List<T>(total);
            for (int i = 0; i < total; i++)
            {
                full.Add(all[i].Item);
            }
            return new AutocompleteSearchPage<T>(full, total);
        }

        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = new List<(T Item, int Rank, string Primary)>();

        foreach (var item in source)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var primary = primaryTextSelector(item) ?? string.Empty;
            List<string>? secondaries = null;

            bool allTokensInPrimary = true;
            bool allTokensMatch = true;

            foreach (var token in tokens)
            {
                if (ContainsIgnoreCaseAndAccents(primary, token))
                {
                    continue;
                }

                allTokensInPrimary = false;

                if (secondaryTextSelectors == null)
                {
                    allTokensMatch = false;
                    break;
                }

                secondaries ??= CollectSecondaryTexts(item, secondaryTextSelectors);
                if (!ContainsInAny(secondaries, token))
                {
                    allTokensMatch = false;
                    break;
                }
            }

            if (!allTokensMatch)
            {
                continue;
            }

            int rank;
            if (InvariantCompare.Compare(primary, trimmed, MatchOptions) == 0)
            {
                rank = 0;
            }
            else if (InvariantCompare.IsPrefix(primary, trimmed, MatchOptions))
            {
                rank = 1;
            }
            else if (allTokensInPrimary)
            {
                rank = 2;
            }
            else
            {
                rank = 3;
            }

            matches.Add((item, rank, primary));
        }

        matches.Sort((a, b) =>
        {
            int rankCmp = a.Rank.CompareTo(b.Rank);
            if (rankCmp != 0)
            {
                return rankCmp;
            }
            return InvariantCompare.Compare(a.Primary, b.Primary, MatchOptions);
        });

        int totalMatches = matches.Count;
        int takeCount = maxItems > 0 ? Math.Min(maxItems, totalMatches) : totalMatches;
        var pageItems = new List<T>(takeCount);
        for (int i = 0; i < takeCount; i++)
        {
            pageItems.Add(matches[i].Item);
        }

        return new AutocompleteSearchPage<T>(pageItems, totalMatches);
    }

    public static bool ContainsIgnoreCaseAndAccents(string? source, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }
        if (string.IsNullOrEmpty(source))
        {
            return false;
        }
        return InvariantCompare.IndexOf(source, value, MatchOptions) >= 0;
    }

    private static List<string> CollectSecondaryTexts<T>(T item, Func<T, IEnumerable<string?>> selector)
    {
        var list = new List<string>();
        var values = selector(item);
        if (values != null)
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    list.Add(v);
                }
            }
        }
        return list;
    }

    private static bool ContainsInAny(List<string> fields, string token)
    {
        for (int i = 0; i < fields.Count; i++)
        {
            if (ContainsIgnoreCaseAndAccents(fields[i], token))
            {
                return true;
            }
        }
        return false;
    }
}
