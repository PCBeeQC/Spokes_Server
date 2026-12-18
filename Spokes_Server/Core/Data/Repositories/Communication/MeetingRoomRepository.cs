using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Communication;

namespace Spokes_Server.Core.Data.Repositories.Communication;

public class MeetingRoomRepository : JsonRepository<MeetingRoom>
{
    public MeetingRoomRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Meetings"))
    {
    }

    public virtual List<MeetingRoom> GetActiveAll()
    {
        EnsureLoaded();
        return _cache.Values
            .Where(m => m.IsActive)
            .OrderByDescending(m => m.CreatedAtUtc)
            .ToList();
    }

    protected override string GetFilePath(MeetingRoom item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
