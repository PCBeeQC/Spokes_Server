using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Services.Collaboration;

namespace Spokes_Server.Core.Data;

/// <summary>
/// Abstract base repository using JSON file persistence with in-memory caching.
/// NOTE: The C# assembly structure intentionally keeps repositories and models within a unified Core layer.
/// While scripting languages (like Python/JS) suffer from circular import failures, C# compiles namespace references
/// globally at compile-time. Bi-directional references between domain entities and repositories are standard DDD
/// aggregates, and separating them into abstract interfaces would add severe over-engineering boilerplate to this monolithic application.
/// </summary>
public abstract class JsonRepository<T> where T : class, IDataEntity
{
    protected readonly DiskPersistenceService _writer;
    private readonly ConcurrentDictionary<string, T> _storage = new();
    private readonly ConcurrentDictionary<string, long> _revisions = new();
    protected readonly string _basePath;
    protected readonly ILogger? _logger;

    // NEW: Store the search pattern (Default to *.json)
    protected readonly string _searchPattern;

    protected volatile bool _isLoaded;
    protected readonly object _loadLock = new();
    private const int EntityLockStripeCount = 64;
    private readonly object[] _entityLockStripes = Enumerable.Range(0, EntityLockStripeCount).Select(_ => new object()).ToArray();
    protected object GetEntityLock(string? id)
    {
        int hash = string.IsNullOrEmpty(id) ? 0 : StringComparer.Ordinal.GetHashCode(id);
        return _entityLockStripes[(hash & 0x7FFFFFFF) % EntityLockStripeCount];
    }

    /// <summary>
    /// Thread-safe in-memory cache. Accessing this property guarantees that <see cref="EnsureLoaded"/> has run.
    /// Derived repositories querying cache directly via <see cref="_cache"/> or <see cref="Cache"/> trigger lazy loading automatically.
    /// </summary>
    protected ConcurrentDictionary<string, T> _cache
    {
        get
        {
            EnsureLoaded();
            return _storage;
        }
    }

    /// <summary>
    /// Thread-safe in-memory cache. Accessing this property guarantees that <see cref="EnsureLoaded"/> has run.
    /// </summary>
    protected ConcurrentDictionary<string, T> Cache => _cache;

    /// <summary>
    /// Direct access to underlying cache storage without triggering <see cref="EnsureLoaded"/>.
    /// Used internally by disk loaders, cache clear operations, and bulk pruning routines.
    /// </summary>
    protected ConcurrentDictionary<string, T> RawCache => _storage;

    public JsonRepository(DiskPersistenceService writer, string basePath, string searchPattern = "*.json")
        : this(writer, basePath, searchPattern, null)
    {
    }

    public JsonRepository(DiskPersistenceService writer, string basePath, string searchPattern, ILogger? logger)
    {
        _writer = writer;
        _basePath = basePath;
        _searchPattern = searchPattern;
        _logger = logger;
    }

    public event Action<T>? OnSaved;
    public event Action<T>? OnDeleted;
    public event Action? OnLoaded;

    /// <summary>
    /// Ensures that the repository state has been loaded from disk.
    /// Thread-safe and idempotent; executed lazily on first read operation if not loaded eagerly.
    /// </summary>
    public virtual void EnsureLoaded()
    {
        if (_isLoaded) return;
        lock (_loadLock)
        {
            if (_isLoaded) return;
            LoadFromDisk();
            _isLoaded = true;
        }
    }

    public virtual List<T> GetAll()
    {
        EnsureLoaded();
        return _cache.Values.ToList();
    }

    public virtual T? GetById(string id)
    {
        EnsureLoaded();
        return _cache.TryGetValue(id, out var item) ? item : null;
    }

    protected virtual void PrepareForSave(T item) { }

    protected virtual void QueueSaveWrite(T item) => _writer.QueueWrite(GetFilePath(item), item);

    /// <summary>
    /// Returns the monotonic in-process revision counter for the specified entity ID (0 if never saved/loaded).
    /// </summary>
    public long GetRevision(string id)
    {
        EnsureLoaded();
        return _revisions.TryGetValue(id, out var rev) ? rev : 0;
    }

    /// <summary>
    /// Persists the entity to the in-memory cache and disk queue without firing <see cref="OnSaved"/>.
    /// Use for private, non-structural preference updates (e.g. recent emojis/GIFs) that must survive
    /// restarts without triggering layout, nav, or access-topology re-renders across the circuit.
    /// </summary>
    public virtual void SaveWithoutNotify(T item)
    {
        SaveWithoutNotifyInternal(item);
    }

    private long SaveWithoutNotifyInternal(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureLoaded();
        lock (GetEntityLock(item.Id))
        {
            PrepareForSave(item);
            _cache[item.Id] = item;
            var revision = _revisions.AddOrUpdate(item.Id, 1, (_, current) => current + 1);
            QueueSaveWrite(item);
            return revision;
        }
    }

    public virtual void Save(T item) => Save(item, originCircuitId: null, actorEmployeeId: null);

    public virtual void Save(T item, string? originCircuitId, string? actorEmployeeId = null)
    {
        var revision = SaveWithoutNotifyInternal(item);
        RaiseOnSaved(item);
        PublishEntityChange(item.Id, revision, EntityChangeKind.Saved, originCircuitId, actorEmployeeId);
    }

    /// <summary>
    /// Atomically clones the current cached entity under its entity lock, applies <paramref name="mutator"/>,
    /// and persists the result if <paramref name="mutator"/> returns true. Prevents lost updates and
    /// partial in-memory cache mutation races across concurrent Blazor circuits.
    /// </summary>
    public virtual bool TryUpdate(
        string id,
        Func<T, bool> mutator,
        out T? updated,
        string? originCircuitId = null,
        string? actorEmployeeId = null)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        EnsureLoaded();

        long revision = 0;
        T? saved = null;

        lock (GetEntityLock(id))
        {
            if (!_cache.TryGetValue(id, out var current))
            {
                updated = null;
                return false;
            }

            var candidate = current.DeepClone()!;
            if (!mutator(candidate))
            {
                updated = current;
                return false;
            }

            PrepareForSave(candidate);
            _cache[candidate.Id] = candidate;
            revision = _revisions.AddOrUpdate(candidate.Id, 1, (_, rev) => rev + 1);
            QueueSaveWrite(candidate);
            saved = candidate;
        }

        updated = saved;
        if (saved != null)
        {
            RaiseOnSaved(saved);
            PublishEntityChange(saved.Id, revision, EntityChangeKind.Saved, originCircuitId, actorEmployeeId);
        }

        return saved != null;
    }

    /// <summary>
    /// Persists <paramref name="localDraft"/> using an atomic 3-way structural JSON merge against the
    /// current cached entity whenever concurrent edits occurred after <paramref name="baseSnapshot"/> was captured.
    /// </summary>
    public virtual void SaveWithMerge(
        T baseSnapshot,
        T localDraft,
        out ThreeWayMergeResult<T> mergeResult,
        string? originCircuitId = null,
        string? actorEmployeeId = null)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(localDraft);
        EnsureLoaded();

        long revision = 0;
        T? entityToPublish = null;

        lock (GetEntityLock(localDraft.Id))
        {
            if (!_cache.TryGetValue(localDraft.Id, out var remoteCurrent))
            {
                // Do not resurrect an entity that was deleted concurrently after baseSnapshot was captured.
                var cloned = localDraft.DeepClone()!;
                mergeResult = new ThreeWayMergeResult<T>(
                    cloned,
                    HadConcurrentChanges: true,
                    AutoMerged: false,
                    ConflictingPaths: ["$"],
                    SkippedDeleted: true);
                return;
            }

            mergeResult = ThreeWayJsonMerger.Merge(baseSnapshot, localDraft, remoteCurrent);
            entityToPublish = mergeResult.MergedEntity;

            PrepareForSave(entityToPublish);
            _cache[entityToPublish.Id] = entityToPublish;
            revision = _revisions.AddOrUpdate(entityToPublish.Id, 1, (_, rev) => rev + 1);
            QueueSaveWrite(entityToPublish);
        }

        RaiseOnSaved(entityToPublish);
        PublishEntityChange(entityToPublish.Id, revision, EntityChangeKind.Saved, originCircuitId, actorEmployeeId);
    }

    public virtual void SaveBatch(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        EnsureLoaded();
        foreach (var item in items)
        {
            Save(item);
        }
    }

    protected virtual void RaiseOnSaved(T item) => OnSaved?.Invoke(item);
    protected virtual void RaiseOnLoaded() => OnLoaded?.Invoke();

    public virtual void Delete(string id) => Delete(id, originCircuitId: null, actorEmployeeId: null);

    public virtual void Delete(string id, string? originCircuitId, string? actorEmployeeId = null)
    {
        EnsureLoaded();
        T? removed = null;
        long revision = 0;
        lock (GetEntityLock(id))
        {
            if (_cache.TryRemove(id, out var item))
            {
                removed = item;
                revision = _revisions.AddOrUpdate(id, 1, (_, rev) => rev + 1);
                var path = GetFilePath(item);
                _writer.QueueDelete(path);
            }
        }
        if (removed != null)
        {
            RaiseOnDeleted(removed);
            PublishEntityChange(removed.Id, revision, EntityChangeKind.Deleted, originCircuitId, actorEmployeeId);
        }
    }

    private void PublishEntityChange(
        string entityId,
        long revision,
        EntityChangeKind kind,
        string? originCircuitId,
        string? actorEmployeeId)
    {
        var ambient = EntityMutationContext.Current;
        _writer.NotifyEntityChanged(
            typeof(T),
            entityId,
            revision,
            kind,
            actorEmployeeId ?? ambient?.ActorEmployeeId,
            originCircuitId ?? ambient?.OriginCircuitId);
    }

    protected virtual void RaiseOnDeleted(T item)
    {
        OnDeleted?.Invoke(item);
        if (item is IHasAssociatedFiles fileBearer)
        {
            _writer.NotifyEntityDeleted(fileBearer);
        }
    }

    protected abstract string GetFilePath(T item);

    protected virtual T? DeserializeLoadedFile(string filePath, string json, out bool needsMigrationWrite)
    {
        needsMigrationWrite = false;
        return JsonSerializer.Deserialize<T>(json);
    }

    // --- THE SMART LOADER ---
    public virtual void LoadFromDisk()
    {
        lock (_loadLock)
        {
            if (!Directory.Exists(_basePath))
            {
                _storage.Clear();
                _revisions.Clear();
                _isLoaded = true;
                RaiseOnLoaded();
                return;
            }

            string[] files = [];
            try
            {
                // Use the specific pattern defined in the Constructor
                files = Directory.GetFiles(_basePath, _searchPattern, SearchOption.AllDirectories);
            }
            catch (IOException ex)
            {
                _logger?.LogError(ex, "[JsonRepo] Failed to read files from {BasePath}", _basePath);
                return;
            }

            var tempItems = new List<T>();
            var itemsToResave = new List<T>();
            foreach (var file in files)
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var item = DeserializeLoadedFile(file, json, out var needsMigrationWrite);
                    if (item != null)
                    {
                        tempItems.Add(item);
                        if (needsMigrationWrite)
                        {
                            itemsToResave.Add(item);
                        }
                    }
                }
                catch (IOException ex)
                {
                    _logger?.LogWarning(ex, "[JsonRepo] Failed to read {File}", file);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[JsonRepo] Failed to deserialize {File}", file);
                }
            }

            _storage.Clear();
            _revisions.Clear();
            foreach (var item in tempItems)
            {
                _storage[item.Id] = item;
                _revisions[item.Id] = 1;
            }
            _isLoaded = true;

            foreach (var item in itemsToResave)
            {
                QueueSaveWrite(item);
            }
        }
        RaiseOnLoaded();
    }

    protected List<T> DeserializeJsonFiles(IEnumerable<string> files, string entityLabel)
    {
        var items = new List<T>();
        foreach (var file in files)
        {
            try
            {
                var json = File.ReadAllText(file);
                var item = JsonSerializer.Deserialize<T>(json);
                if (item != null) items.Add(item);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error loading {EntityLabel} {File}", entityLabel, file);
            }
        }
        return items;
    }

    protected List<T> ReadProjectSubfolderFromDisk(string subfolderName, string entityLabel)
    {
        var projectsPath = Path.Combine(_basePath, "Projects");
        if (!Directory.Exists(projectsPath))
        {
            return new List<T>();
        }

        var files = Directory.GetFiles(projectsPath, "*.json", SearchOption.AllDirectories)
            .Where(f => f.Contains(subfolderName + Path.DirectorySeparatorChar));
        return DeserializeJsonFiles(files, entityLabel);
    }

    protected void LoadProjectSubfolderFromDisk(string subfolderName, string entityLabel)
    {
        lock (_loadLock)
        {
            var items = ReadProjectSubfolderFromDisk(subfolderName, entityLabel);
            RawCache.Clear();
            _revisions.Clear();
            foreach (var item in items)
            {
                RawCache[item.Id] = item;
                _revisions[item.Id] = 1;
            }
            _isLoaded = true;
        }
        RaiseOnLoaded();
    }

    // NEW: Clear the cache (Used for Restore)
    public virtual void Clear()
    {
        lock (_loadLock)
        {
            _storage.Clear();
            _revisions.Clear();
            _isLoaded = true;
        }
        RaiseOnLoaded();
    }
}
