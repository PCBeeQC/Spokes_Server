using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Core.Services.Maintenance;

/// <summary>
/// Shared file scanner for enumerating server data files eligible for backup.
/// Used by both local archive backups and direct file-tree remote destinations (such as GitHub).
/// </summary>
public static class BackupFileScanner
{
    public static (List<(FileInfo File, string RelativePath)> Files, long TotalBytes) ScanCandidateFiles(
        string dataPath,
        bool includeEmployeeEmails,
        IEnumerable<IBackupScopeContributor>? scopeContributors = null)
    {
        var candidateFiles = new List<(FileInfo File, string RelativePath)>();
        long totalBytes = 0;

        if (string.IsNullOrWhiteSpace(dataPath))
        {
            return (candidateFiles, 0);
        }

        var dataDir = new DirectoryInfo(dataPath);
        if (!dataDir.Exists)
        {
            return (candidateFiles, 0);
        }

        var exclusionFilters = scopeContributors?
            .Where(c => c != null)
            .Select(c => c.CreatePathExclusionFilter(includeEmployeeEmails))
            .ToList();

        foreach (var file in dataDir.GetFiles("*", SearchOption.AllDirectories))
        {
            // Skip the Backups folder and temp files
            var relativePath = Path.GetRelativePath(dataPath, file.FullName);
            if (relativePath.StartsWith("Backups", StringComparison.OrdinalIgnoreCase) &&
                (relativePath.Length == 7 || relativePath[7] == Path.DirectorySeparatorChar || relativePath[7] == Path.AltDirectorySeparatorChar))
            {
                continue;
            }

            if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalizedRelPath = relativePath.Replace('\\', '/');

            if (exclusionFilters != null && IsExcludedByContributors(normalizedRelPath, exclusionFilters))
            {
                continue;
            }

            candidateFiles.Add((file, normalizedRelPath));
            totalBytes += file.Length;
        }

        return (candidateFiles, totalBytes);
    }

    private static bool IsExcludedByContributors(string normalizedRelPath, List<Func<string, bool>> exclusionFilters)
    {
        for (int i = 0; i < exclusionFilters.Count; i++)
        {
            if (exclusionFilters[i](normalizedRelPath))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsCompletedBackupArchiveFileName(string? fileName, bool requireSpokesPrefix = false)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = Path.GetFileName(fileName.Trim());
        if (name.StartsWith(".", StringComparison.Ordinal)) return false;
        if (name.EndsWith(".tmp.zip", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
        if (requireSpokesPrefix && !name.StartsWith("Spokes_Backup_", StringComparison.OrdinalIgnoreCase)) return false;
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".spkbackup", StringComparison.OrdinalIgnoreCase);
    }
}
