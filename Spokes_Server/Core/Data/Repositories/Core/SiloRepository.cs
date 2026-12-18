using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class SiloRepository : JsonRepository<Silo>
{
    public SiloRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Silos"))
    {
    }

    protected override string GetFilePath(Silo entity) =>
        Path.Combine(_basePath, $"{entity.Id}.json");

    public override void LoadFromDisk()
    {
        base.LoadFromDisk();
        foreach (var silo in _cache.Values)
        {
            silo.Normalize();
        }
    }

    public override void Save(Silo entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Normalize();
        base.Save(entity);
    }

    public virtual bool HasAnySilos()
    {
        EnsureLoaded();
        return !_cache.IsEmpty;
    }

    public virtual Silo? GetDefaultSilo()
    {
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(s => s.IsDefault)
            ?? GetById(SiloConstants.DefaultSiloId)
            ?? _cache.Values.OrderBy(s => s.DisplayOrder).ThenBy(s => s.CreatedAtUtc).FirstOrDefault();
    }

    public virtual List<Silo> GetOrdered()
    {
        EnsureLoaded();
        return _cache.Values
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAtUtc)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public virtual List<Silo> GetSilosForUser(string? employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(s => s.IsMember(employeeId))
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAtUtc)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public virtual HashSet<string> GetUserSiloIds(string? employeeId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(employeeId)) return result;
        EnsureLoaded();
        foreach (var silo in _cache.Values)
        {
            if (silo.IsMember(employeeId))
            {
                result.Add(silo.Id);
            }
        }
        return result;
    }

    public virtual List<Silo> GetManagedSilos(string? employeeId, bool isEffectiveAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(s => s.IsManager(employeeId) || (isEffectiveAdmin && s.IsMember(employeeId)))
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.CreatedAtUtc)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public virtual bool IsUserInSilo(string? siloId, string? employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return false;
        var resolvedId = SiloConstants.NormalizeSiloId(siloId);
        var silo = GetById(resolvedId);
        return silo != null && silo.IsMember(employeeId);
    }

    public virtual bool IsUserSuspendedInSilo(string? siloId, string? employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return false;
        var resolvedId = SiloConstants.NormalizeSiloId(siloId);
        var silo = GetById(resolvedId);
        return silo != null && silo.IsSuspendedMember(employeeId);
    }

    public virtual bool IsUserManagerOfSilo(string? siloId, string? employeeId, bool isEffectiveAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return false;
        var resolvedId = SiloConstants.NormalizeSiloId(siloId);
        var silo = GetById(resolvedId);
        if (silo == null) return false;
        return silo.IsManager(employeeId) || (isEffectiveAdmin && silo.IsMember(employeeId));
    }

    public virtual bool IsAnySiloManager(string? employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return false;
        EnsureLoaded();
        return _cache.Values.Any(s => s.IsManager(employeeId));
    }

    public virtual bool DoUsersShareSilo(string? employeeA, string? employeeB)
    {
        if (string.IsNullOrWhiteSpace(employeeA) || string.IsNullOrWhiteSpace(employeeB)) return false;
        if (string.Equals(employeeA, employeeB, StringComparison.Ordinal)) return true;
        EnsureLoaded();
        return _cache.Values.Any(s => s.IsMember(employeeA) && s.IsMember(employeeB));
    }
}
