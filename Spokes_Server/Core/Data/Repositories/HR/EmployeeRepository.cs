using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Data.Repositories.HR;

public class EmployeeRepository : JsonRepository<Employee>
{
    private sealed record EncryptedStringSlot(
        string FieldName,
        Func<Employee, string> Getter,
        Action<Employee, string> Setter);

    private static readonly EncryptedStringSlot[] EncryptedStringSlots =
    [
        new(nameof(Employee.PhoneNumber), e => e.PhoneNumber, (e, v) => e.PhoneNumber = v),
        new(nameof(Employee.Address), e => e.Address, (e, v) => e.Address = v)
    ];

    private readonly EncryptedFieldCipherCache _cipherCache;

    public EmployeeRepository(DiskPersistenceService writer, IConfiguration config)
        : this(writer, config, null, null)
    {
    }

    public EmployeeRepository(DiskPersistenceService writer, IConfiguration config, ILogger<EmployeeRepository>? logger)
        : this(writer, config, logger, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public EmployeeRepository(
        DiskPersistenceService writer,
        IConfiguration config,
        ILogger<EmployeeRepository>? logger = null,
        EncryptionService? encryptionService = null)
        // FIX: Tell the base class to ONLY look for "profile.json" files
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Employees"), "profile.json", logger)
    {
        _cipherCache = new EncryptedFieldCipherCache(encryptionService ?? new EncryptionService(config));
    }

    protected override string GetFilePath(Employee item) =>
        Path.Combine(_basePath, item.Id, "profile.json");

    /// <summary>
    /// Gets all active, non-system, non-suspended, non-banned employees eligible for assignment and selection.
    /// </summary>
    public virtual List<Employee> GetActiveEmployees() => GetAll().Where(e => e.IsSelectable).ToList();

    protected override void PrepareForSave(Employee item) => NormalizeInMemoryFields(item);

    protected override void QueueSaveWrite(Employee item) => QueueEncryptedWrite(item);

    public override void LoadFromDisk()
    {
        lock (_loadLock)
        {
            if (!Directory.Exists(_basePath))
            {
                RawCache.Clear();
                _isLoaded = true;
                RaiseOnLoaded();
                return;
            }

            string[] files = [];
            try
            {
                files = Directory.GetFiles(_basePath, _searchPattern, SearchOption.AllDirectories);
            }
            catch (IOException ex)
            {
                _logger?.LogError(ex, "[EmployeeRepository] Failed to read files from {BasePath}", _basePath);
                return;
            }

            var itemsToResave = new List<Employee>();
            RawCache.Clear();
            foreach (var file in files)
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var rootNode = JsonNode.Parse(json)?.AsObject();
                    if (rootNode == null) continue;

                    var employeeIdHint = rootNode["Id"]?.GetValue<string>() ?? file;
                    bool needsMigrationWrite = DecryptLoadedJson(rootNode, employeeIdHint);

                    var emp = rootNode.Deserialize<Employee>();
                    if (emp == null) continue;

                    RawCache[emp.Id] = emp;
                    if (needsMigrationWrite)
                    {
                        itemsToResave.Add(emp);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[EmployeeRepository] Failed to deserialize {File}", file);
                }
            }

            _isLoaded = true;
            foreach (var emp in itemsToResave)
            {
                QueueEncryptedWrite(emp);
            }

            RaiseOnLoaded();
        }
    }

    private bool DecryptLoadedJson(JsonObject rootNode, string employeeId)
    {
        bool needsMigrationWrite = false;

        foreach (var slot in EncryptedStringSlots)
        {
            if (_cipherCache.DecryptStringNode(rootNode, slot.FieldName, CacheKey(employeeId, slot.FieldName)))
            {
                needsMigrationWrite = true;
            }
        }

        return needsMigrationWrite;
    }

    private void NormalizeInMemoryFields(Employee item)
    {
        foreach (var slot in EncryptedStringSlots)
        {
            var normalized = _cipherCache.NormalizeInMemory(CacheKey(item.Id, slot.FieldName), slot.Getter(item));
            slot.Setter(item, normalized);
        }
    }

    private void QueueEncryptedWrite(Employee item)
    {
        var rootNode = JsonSerializer.SerializeToNode(item)?.AsObject() ?? new JsonObject();

        foreach (var slot in EncryptedStringSlots)
        {
            rootNode[slot.FieldName] = _cipherCache.EncryptForDisk(CacheKey(item.Id, slot.FieldName), slot.Getter(item));
        }

        var utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(rootNode, EncryptedFieldCipherCache.WriteIndentedOptions);
        _writer.QueueWriteBytes(GetFilePath(item), utf8Bytes);
    }

    private static string CacheKey(string employeeId, string field) => $"{employeeId}:{field}";
}
