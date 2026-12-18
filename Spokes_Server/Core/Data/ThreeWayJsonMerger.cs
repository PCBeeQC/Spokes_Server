using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spokes_Server.Core.Data;

public sealed record ThreeWayMergeResult<T>(
    T MergedEntity,
    bool HadConcurrentChanges,
    bool AutoMerged,
    IReadOnlyList<string> ConflictingPaths,
    bool SkippedDeleted = false) where T : class;

/// <summary>
/// Pure deterministic 3-way structural JSON merger comparing a base snapshot, a local draft,
/// and the current remote/repository entity. Non-overlapping scalar properties, nested objects,
/// keyed collections (items with string "Id"), and append-only audit arrays (e.g. History)
/// are merged cleanly without data loss.
/// </summary>
public static class ThreeWayJsonMerger
{
    public static ThreeWayMergeResult<T> Merge<T>(
        T baseSnapshot,
        T localDraft,
        T remoteCurrent,
        JsonSerializerOptions? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(localDraft);
        ArgumentNullException.ThrowIfNull(remoteCurrent);

        var baseNode = JsonSerializer.SerializeToNode(baseSnapshot, options);
        var localNode = JsonSerializer.SerializeToNode(localDraft, options);
        var remoteNode = JsonSerializer.SerializeToNode(remoteCurrent, options);

        if (JsonNode.DeepEquals(baseNode, remoteNode))
        {
            // No concurrent remote changes occurred since baseSnapshot was captured.
            var clone = JsonSerializer.Deserialize<T>(localNode, options)
                ?? throw new InvalidOperationException($"Failed to deserialize merged entity of type {typeof(T).Name}.");
            return new ThreeWayMergeResult<T>(clone, HadConcurrentChanges: false, AutoMerged: false, ConflictingPaths: []);
        }

        if (JsonNode.DeepEquals(baseNode, localNode))
        {
            // Local draft made no changes; keep remote state intact.
            var clone = JsonSerializer.Deserialize<T>(remoteNode, options)
                ?? throw new InvalidOperationException($"Failed to deserialize merged entity of type {typeof(T).Name}.");
            return new ThreeWayMergeResult<T>(clone, HadConcurrentChanges: true, AutoMerged: true, ConflictingPaths: []);
        }

        var conflicts = new List<string>();
        var mergedNode = MergeNodes(baseNode, localNode, remoteNode, path: string.Empty, conflicts);
        var mergedEntity = JsonSerializer.Deserialize<T>(mergedNode, options)
            ?? throw new InvalidOperationException($"Failed to deserialize merged entity of type {typeof(T).Name}.");

        return new ThreeWayMergeResult<T>(
            mergedEntity,
            HadConcurrentChanges: true,
            AutoMerged: conflicts.Count == 0,
            ConflictingPaths: conflicts);
    }

    private static JsonNode? MergeNodes(
        JsonNode? baseNode,
        JsonNode? localNode,
        JsonNode? remoteNode,
        string path,
        List<string> conflicts)
    {
        if (JsonNode.DeepEquals(localNode, remoteNode))
        {
            return remoteNode?.DeepClone();
        }

        if (JsonNode.DeepEquals(baseNode, localNode))
        {
            return remoteNode?.DeepClone();
        }

        if (JsonNode.DeepEquals(baseNode, remoteNode))
        {
            return localNode?.DeepClone();
        }

        if (localNode is JsonObject localObj && remoteNode is JsonObject remoteObj)
        {
            return MergeObjects(baseNode as JsonObject, localObj, remoteObj, path, conflicts);
        }

        if (localNode is JsonArray localArr && remoteNode is JsonArray remoteArr)
        {
            return MergeArrays(baseNode as JsonArray, localArr, remoteArr, path, conflicts);
        }

        // True leaf conflict: both sides modified the same scalar or changed structural kind.
        // Preserve the saving user's intentional edit while surfacing the conflict path.
        conflicts.Add(string.IsNullOrEmpty(path) ? "$" : path);
        return localNode?.DeepClone();
    }

    private static JsonObject MergeObjects(
        JsonObject? baseObj,
        JsonObject localObj,
        JsonObject remoteObj,
        string path,
        List<string> conflicts)
    {
        var result = new JsonObject();
        var allKeys = new HashSet<string>(StringComparer.Ordinal);

        if (baseObj != null)
        {
            foreach (var kv in baseObj) allKeys.Add(kv.Key);
        }
        foreach (var kv in remoteObj) allKeys.Add(kv.Key);
        foreach (var kv in localObj) allKeys.Add(kv.Key);

        foreach (var key in allKeys)
        {
            JsonNode? bVal = null;
            bool inBase = baseObj != null && baseObj.TryGetPropertyValue(key, out bVal);
            bool inLocal = localObj.TryGetPropertyValue(key, out var lVal);
            bool inRemote = remoteObj.TryGetPropertyValue(key, out var rVal);

            var childPath = string.IsNullOrEmpty(path) ? key : $"{path}.{key}";

            if (!inLocal && !inRemote)
            {
                continue;
            }

            if (inBase && !inLocal && inRemote)
            {
                // Local removed this property. Keep removal unless remote also changed it.
                if (JsonNode.DeepEquals(bVal, rVal))
                {
                    continue;
                }
                conflicts.Add(childPath);
                result[key] = rVal?.DeepClone();
                continue;
            }

            if (inBase && inLocal && !inRemote)
            {
                // Remote removed this property. Keep removal unless local modified it.
                if (JsonNode.DeepEquals(bVal, lVal))
                {
                    continue;
                }
                conflicts.Add(childPath);
                result[key] = lVal?.DeepClone();
                continue;
            }

            if (!inBase)
            {
                if (inLocal && !inRemote)
                {
                    result[key] = lVal?.DeepClone();
                    continue;
                }
                if (!inLocal && inRemote)
                {
                    result[key] = rVal?.DeepClone();
                    continue;
                }
            }

            result[key] = MergeNodes(bVal, lVal, rVal, childPath, conflicts);
        }

        return result;
    }

    private static JsonArray MergeArrays(
        JsonArray? baseArr,
        JsonArray localArr,
        JsonArray remoteArr,
        string path,
        List<string> conflicts)
    {
        if (IsKeyedObjectArray(baseArr, localArr, remoteArr))
        {
            return MergeKeyedArrays(baseArr, localArr, remoteArr, path, conflicts);
        }

        // Append-only audit logs (e.g. DocumentHistoryEntry lists without "Id"):
        // If base is a prefix of both local and remote, preserve base + remote appends + local appends.
        if (IsAppendOnlyMergeable(baseArr, localArr, remoteArr))
        {
            var merged = new JsonArray();
            var baseCount = baseArr?.Count ?? 0;
            for (int i = 0; i < remoteArr.Count; i++)
            {
                merged.Add(remoteArr[i]?.DeepClone());
            }
            for (int i = baseCount; i < localArr.Count; i++)
            {
                var candidate = localArr[i];
                bool alreadyPresent = false;
                for (int j = baseCount; j < remoteArr.Count; j++)
                {
                    if (JsonNode.DeepEquals(remoteArr[j], candidate))
                    {
                        alreadyPresent = true;
                        break;
                    }
                }
                if (!alreadyPresent)
                {
                    merged.Add(candidate?.DeepClone());
                }
            }
            return merged;
        }

        // Primitive set-like arrays (e.g. string[] tags/permissions/IDs): merge additions & removals.
        if (IsPrimitiveArray(baseArr, localArr, remoteArr))
        {
            return MergePrimitiveArrays(baseArr, localArr, remoteArr);
        }

        conflicts.Add(string.IsNullOrEmpty(path) ? "$" : path);
        return (JsonArray)localArr.DeepClone();
    }

    private static bool IsKeyedObjectArray(JsonArray? baseArr, JsonArray localArr, JsonArray remoteArr)
    {
        bool sawAny = false;
        foreach (var arr in new[] { baseArr, localArr, remoteArr })
        {
            if (arr == null) continue;
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr)
            {
                sawAny = true;
                if (item is not JsonObject obj) return false;
                if (!TryGetEntityKey(obj, out var id) || !seenIds.Add(id)) return false;
            }
        }
        return sawAny;
    }

    private static bool TryGetEntityKey(JsonObject obj, out string id)
    {
        if (obj.TryGetPropertyValue("Id", out var idNode) && idNode is JsonValue val && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            id = s;
            return true;
        }
        id = string.Empty;
        return false;
    }

    private static JsonArray MergeKeyedArrays(
        JsonArray? baseArr,
        JsonArray localArr,
        JsonArray remoteArr,
        string path,
        List<string> conflicts)
    {
        var baseMap = IndexByKey(baseArr);
        var localMap = IndexByKey(localArr);

        var result = new JsonArray();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        // Preserve remote order for existing/remote-added items, merging local edits or honoring local deletes.
        foreach (var item in remoteArr)
        {
            if (item is not JsonObject rObj || !TryGetEntityKey(rObj, out var id)) continue;

            bool inBase = baseMap.TryGetValue(id, out var bObj);
            bool inLocal = localMap.TryGetValue(id, out var lObj);

            if (inBase && !inLocal)
            {
                // Local deleted this item. Drop it unless remote modified it concurrently.
                if (JsonNode.DeepEquals(bObj, rObj))
                {
                    emitted.Add(id);
                    continue;
                }
                conflicts.Add($"{path}[Id={id}]");
                result.Add(rObj.DeepClone());
                emitted.Add(id);
                continue;
            }

            if (inLocal)
            {
                var mergedItem = MergeNodes(bObj, lObj, rObj, $"{path}[Id={id}]", conflicts);
                if (mergedItem != null) result.Add(mergedItem);
                emitted.Add(id);
            }
            else
            {
                // Remote newly added this item.
                result.Add(rObj.DeepClone());
                emitted.Add(id);
            }
        }

        // Append items added locally (or modified locally after remote deleted them).
        foreach (var item in localArr)
        {
            if (item is not JsonObject lObj || !TryGetEntityKey(lObj, out var id)) continue;
            if (emitted.Contains(id)) continue;

            bool inBase = baseMap.TryGetValue(id, out var bObj);
            if (inBase)
            {
                // Remote deleted this item. Honor remote delete unless local modified it.
                if (JsonNode.DeepEquals(bObj, lObj))
                {
                    continue;
                }
                conflicts.Add($"{path}[Id={id}]");
            }

            result.Add(lObj.DeepClone());
            emitted.Add(id);
        }

        return result;
    }

    private static Dictionary<string, JsonObject> IndexByKey(JsonArray? arr)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (arr == null) return map;
        foreach (var item in arr)
        {
            if (item is JsonObject obj && TryGetEntityKey(obj, out var id))
            {
                map[id] = obj;
            }
        }
        return map;
    }

    private static bool IsAppendOnlyMergeable(JsonArray? baseArr, JsonArray localArr, JsonArray remoteArr)
    {
        int baseCount = baseArr?.Count ?? 0;
        if (localArr.Count < baseCount || remoteArr.Count < baseCount) return false;
        if (baseCount == 0 && (localArr.Count == 0 || remoteArr.Count == 0)) return false;

        // Require elements to be objects (e.g. DocumentHistoryEntry) and base to match prefix of both.
        foreach (var arr in new[] { baseArr, localArr, remoteArr })
        {
            if (arr == null) continue;
            foreach (var item in arr)
            {
                if (item is not JsonObject) return false;
            }
        }

        for (int i = 0; i < baseCount; i++)
        {
            if (!JsonNode.DeepEquals(baseArr![i], localArr[i]) || !JsonNode.DeepEquals(baseArr[i], remoteArr[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPrimitiveArray(JsonArray? baseArr, JsonArray localArr, JsonArray remoteArr)
    {
        foreach (var arr in new[] { baseArr, localArr, remoteArr })
        {
            if (arr == null) continue;
            foreach (var item in arr)
            {
                if (item != null && item is not JsonValue) return false;
            }
        }
        return true;
    }

    private static JsonArray MergePrimitiveArrays(JsonArray? baseArr, JsonArray localArr, JsonArray remoteArr)
    {
        var baseSet = new HashSet<string>((baseArr ?? []).Select(SerializeCanonical), StringComparer.Ordinal);
        var localSet = new HashSet<string>(localArr.Select(SerializeCanonical), StringComparer.Ordinal);
        var remoteSet = new HashSet<string>(remoteArr.Select(SerializeCanonical), StringComparer.Ordinal);

        var result = new JsonArray();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        // Keep items in remote that weren't removed locally.
        foreach (var item in remoteArr)
        {
            var key = SerializeCanonical(item);
            bool removedLocally = baseSet.Contains(key) && !localSet.Contains(key);
            if (!removedLocally && emitted.Add(key))
            {
                result.Add(item?.DeepClone());
            }
        }

        // Add items newly added locally.
        foreach (var item in localArr)
        {
            var key = SerializeCanonical(item);
            bool addedLocally = !baseSet.Contains(key);
            if (addedLocally && !remoteSet.Contains(key) && emitted.Add(key))
            {
                result.Add(item?.DeepClone());
            }
        }

        return result;
    }

    private static string SerializeCanonical(JsonNode? node) => node?.ToJsonString() ?? "null";
}
