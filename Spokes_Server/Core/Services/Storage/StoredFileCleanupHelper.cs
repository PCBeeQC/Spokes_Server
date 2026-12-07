using System;
using System.IO;
using Microsoft.Extensions.Logging;

namespace Spokes_Server.Core.Services.Storage;

/// <summary>
/// Shared helper for deleting stored upload files (and companion thumbnails) when destroying
/// chat channels, projects, albums, or deleted-user media, supporting both <see cref="IFileService"/>
/// and fallback path resolution when optional DI services are absent.
/// </summary>
public static class StoredFileCleanupHelper
{
    public static void DeleteFileWithThumbnail(
        string dataPath,
        IFileService? fileService,
        string? fileIdentifier,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(fileIdentifier))
        {
            return;
        }

        if (fileService != null)
        {
            try
            {
                fileService.DeleteAsync(fileIdentifier).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to delete stored file {FileIdentifier} via IFileService", fileIdentifier);
            }
            return;
        }

        try
        {
            var fullPath = TryResolveFallbackPhysicalPath(dataPath, fileIdentifier);
            if (string.IsNullOrEmpty(fullPath))
            {
                return;
            }

            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            CleanupCompanionThumbnailsAndEmptyDir(fullPath, pruneRootPath: null);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to delete stored file {FileIdentifier} via fallback cleanup", fileIdentifier);
        }
    }

    internal static void CleanupCompanionThumbnailsAndEmptyDir(
        string physicalPath,
        string? pruneRootPath,
        ThumbnailCacheService? thumbnailCache = null)
    {
        thumbnailCache?.InvalidateFileAndThumbnails(physicalPath);
        var directory = Path.GetDirectoryName(physicalPath);
        var fileName = Path.GetFileName(physicalPath);
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(physicalPath);
        if (!string.IsNullOrEmpty(directory) &&
            !string.IsNullOrEmpty(fileName) &&
            !string.IsNullOrEmpty(fileNameWithoutExt) &&
            !fileName.EndsWith("_thumb.jpg", StringComparison.OrdinalIgnoreCase) &&
            !fileName.EndsWith("_thumb_sm.jpg", StringComparison.OrdinalIgnoreCase) &&
            !fileNameWithoutExt.EndsWith("_thumb", StringComparison.OrdinalIgnoreCase) &&
            !fileNameWithoutExt.EndsWith("_thumb_sm", StringComparison.OrdinalIgnoreCase))
        {
            var canonicalThumbPath = Path.Combine(directory, FileService.GetThumbnailFileName(fileName));
            if (File.Exists(canonicalThumbPath))
            {
                try { File.Delete(canonicalThumbPath); } catch { /* Ignore thumbnail delete error */ }
            }

            var smallThumbPath = Path.Combine(directory, FileService.GetThumbnailFileName(fileName, small: true));
            if (File.Exists(smallThumbPath))
            {
                try { File.Delete(smallThumbPath); } catch { /* Ignore thumbnail delete error */ }
            }

            var legacyThumbPath = Path.Combine(directory, $"{fileNameWithoutExt}_thumb.jpg");
            if (File.Exists(legacyThumbPath))
            {
                try { File.Delete(legacyThumbPath); } catch { /* Ignore thumbnail delete error */ }
            }
        }

        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(pruneRootPath))
        {
            var fullDirPath = Path.GetFullPath(directory);
            var fullBasePath = Path.GetFullPath(pruneRootPath);
            if (fullDirPath.StartsWith(fullBasePath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fullDirPath, fullBasePath, StringComparison.OrdinalIgnoreCase) &&
                !Directory.EnumerateFileSystemEntries(fullDirPath).Any())
            {
                try { Directory.Delete(fullDirPath); } catch { /* Ignore */ }
            }
            return;
        }

        if (Directory.GetFiles(directory).Length == 0 && Directory.GetDirectories(directory).Length == 0)
        {
            try { Directory.Delete(directory); } catch { /* Ignore */ }
        }
    }

    private static string? TryResolveFallbackPhysicalPath(string dataPath, string fileIdentifier)
    {
        if (string.IsNullOrWhiteSpace(dataPath))
        {
            return null;
        }

        var clean = fileIdentifier.Split('?', '#')[0].Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(clean) || clean.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        const string thumbPrefix = "/spokesapi/files/thumb/";
        const string filesPrefix = "/spokesapi/files/";
        if (clean.StartsWith(thumbPrefix, StringComparison.OrdinalIgnoreCase))
        {
            clean = filesPrefix + clean[thumbPrefix.Length..];
        }

        if (clean.StartsWith(filesPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var relative = clean[filesPrefix.Length..].TrimStart('/');
            var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 3)
            {
                return null;
            }

            foreach (var seg in segments)
            {
                if (seg is "." or ".." || seg.Contains(':'))
                {
                    return null;
                }
            }

            var uploadsRoot = Path.GetFullPath(Path.Combine(dataPath, "Uploads"));
            var resolved = Path.GetFullPath(Path.Combine(uploadsRoot, segments[0], segments[1], segments[2]));
            return resolved.StartsWith(uploadsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? resolved
                : null;
        }

        var relativePath = clean.TrimStart('/');
        if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath))
        {
            return null;
        }

        var root = Path.GetFullPath(dataPath);
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }
}
