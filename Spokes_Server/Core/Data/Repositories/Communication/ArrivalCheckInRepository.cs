namespace Spokes_Server.Core.Data.Repositories.Communication;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Communication;

/// <summary>
/// File-backed JSON repository for <see cref="ArrivalCheckIn"/> entities.
/// </summary>
public class ArrivalCheckInRepository : JsonRepository<ArrivalCheckIn>
{
    protected ArrivalCheckInRepository()
        : base(null!, "Data", "*.json", null)
    {
        _isLoaded = true;
    }

    public ArrivalCheckInRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "ArrivalCheckIns"), "*.json")
    {
    }

    protected override string GetFilePath(ArrivalCheckIn item) =>
        Path.Combine(_basePath, $"{item.Id}.json");

    public virtual List<ArrivalCheckIn> GetByChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return [];
        }

        return GetAll()
            .Where(c => string.Equals(c.ChannelId, channelId, StringComparison.Ordinal))
            .OrderByDescending(c => c.CreatedAtUtc)
            .ToList();
    }

    public virtual List<ArrivalCheckIn> GetActiveBySender(string senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId))
        {
            return [];
        }

        return GetAll()
            .Where(c => c.Status == ArrivalCheckInStatus.OnTheWay &&
                        string.Equals(c.SenderId, senderId, StringComparison.Ordinal))
            .OrderByDescending(c => c.CreatedAtUtc)
            .ToList();
    }

    public virtual List<ArrivalCheckIn> GetAllActive()
    {
        return GetAll()
            .Where(c => c.Status == ArrivalCheckInStatus.OnTheWay)
            .ToList();
    }
}
