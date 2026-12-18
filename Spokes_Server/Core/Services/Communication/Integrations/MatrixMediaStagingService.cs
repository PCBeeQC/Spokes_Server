using System;
using System.Collections.Concurrent;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public sealed record StagedMatrixMedia(
    string MediaId,
    string BotId,
    string TempContextId,
    string FileName,
    string ContentType,
    long SizeBytes,
    DateTime CreatedAtUtc);

/// <summary>
/// Tracks Matrix media uploaded via <c>POST /_matrix/media/v3/upload</c> before it is attached
/// to a target channel via <c>m.image</c>/<c>m.file</c>, plus idempotent Matrix <c>txnId</c> responses.
/// </summary>
public class MatrixMediaStagingService
{
    public const int MaxStagedFilesPerBot = 25;
    public const long MaxStagedBytesPerBot = 100L * 1024 * 1024;
    private static readonly TimeSpan StagedMediaTtl = TimeSpan.FromHours(2);

    private sealed record TxnEntry(string EventId, DateTime CreatedAtUtc);

    private readonly ConcurrentDictionary<string, StagedMatrixMedia> _staged = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TxnEntry> _txnCache = new(StringComparer.Ordinal);

    public bool CanStageForBot(string botId, long incomingBytes, out string? reason)
    {
        PruneExpired();
        int count = 0;
        long totalBytes = 0;
        var cutoff = DateTime.UtcNow - StagedMediaTtl;
        foreach (var item in _staged.Values)
        {
            if (item.CreatedAtUtc < cutoff) continue;
            if (string.Equals(item.BotId, botId, StringComparison.Ordinal))
            {
                count++;
                totalBytes += Math.Max(0, item.SizeBytes);
            }
        }

        if (count >= MaxStagedFilesPerBot)
        {
            reason = $"Bot has reached the maximum of {MaxStagedFilesPerBot} pending staged media uploads.";
            return false;
        }
        if (totalBytes + Math.Max(0, incomingBytes) > MaxStagedBytesPerBot)
        {
            reason = $"Bot staged media quota ({MaxStagedBytesPerBot / (1024 * 1024)} MB) exceeded.";
            return false;
        }

        reason = null;
        return true;
    }

    public void RegisterStagedMedia(StagedMatrixMedia media)
    {
        PruneExpired();
        _staged[media.MediaId] = media;
    }

    public bool RemoveStagedMedia(string mediaId, string botId)
    {
        if (_staged.TryGetValue(mediaId, out var existing) &&
            string.Equals(existing.BotId, botId, StringComparison.Ordinal))
        {
            return _staged.TryRemove(mediaId, out _);
        }
        return false;
    }

    public bool TryGetStagedMedia(string mediaId, string botId, out StagedMatrixMedia? media)
    {
        if (_staged.TryGetValue(mediaId, out var found) &&
            string.Equals(found.BotId, botId, StringComparison.Ordinal))
        {
            media = found;
            return true;
        }
        media = null;
        return false;
    }

    public bool TryGetTxnEventId(string botId, string roomId, string txnId, out string? eventId)
    {
        var key = $"{botId}|{roomId}|{txnId}";
        if (_txnCache.TryGetValue(key, out var entry) &&
            (DateTime.UtcNow - entry.CreatedAtUtc) < TimeSpan.FromMinutes(15))
        {
            eventId = entry.EventId;
            return true;
        }
        eventId = null;
        return false;
    }

    public void RememberTxnEventId(string botId, string roomId, string txnId, string eventId)
    {
        PruneExpired();
        _txnCache[$"{botId}|{roomId}|{txnId}"] = new TxnEntry(eventId, DateTime.UtcNow);
    }

    private void PruneExpired()
    {
        var now = DateTime.UtcNow;
        if (_staged.Count > 500)
        {
            foreach (var kv in _staged)
            {
                if (now - kv.Value.CreatedAtUtc > TimeSpan.FromHours(2))
                {
                    _staged.TryRemove(kv.Key, out _);
                }
            }
        }

        if (_txnCache.Count > 2000)
        {
            foreach (var kv in _txnCache)
            {
                if (now - kv.Value.CreatedAtUtc > TimeSpan.FromMinutes(20))
                {
                    _txnCache.TryRemove(kv.Key, out _);
                }
            }
        }
    }
}
