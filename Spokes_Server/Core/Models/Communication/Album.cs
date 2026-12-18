namespace Spokes_Server.Core.Models.Communication;

using System.Text.Json.Serialization;
using Spokes_Server.Core.Data;

using System.Collections.Generic;
using System.Linq;

public class Album : IDataEntity, IHasAssociatedFiles
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        return obj is Album other && Id == other.Id;
    }

    public override int GetHashCode() => Id?.GetHashCode() ?? base.GetHashCode();
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? EncryptedDescription { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public List<string> SharedWithChannelIds { get; set; } = [];
    public Dictionary<string, DateTime> ChannelSharedAtUtc { get; set; } = [];
    public List<string> ContributorUserIds { get; set; } = [];
    public List<string> CaptionRestrictedContributorIds { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public bool IsEncrypted { get; set; } = true;
    public Dictionary<string, string> EncryptedAlbumKeys { get; set; } = [];
    public AlbumQualityOverrides? QualityOverrides { get; set; }
    public List<AlbumMedia> Media { get; set; } = [];

    public IEnumerable<string> GetAssociatedFilePaths()
    {
        if (Media == null || string.IsNullOrWhiteSpace(Id))
        {
            return Enumerable.Empty<string>();
        }

        var expectedPrefix = $"/spokesapi/files/albums/{Id}/";
        return Media
            .Select(m => m.FilePath)
            .Where(p =>
            {
                if (string.IsNullOrWhiteSpace(p)) return false;
                var clean = p.Split('?', '#')[0].Trim();
                if (!clean.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) return false;
                var fileSegment = clean[expectedPrefix.Length..];
                return !string.IsNullOrWhiteSpace(fileSegment) &&
                       !fileSegment.Contains('/', StringComparison.Ordinal) &&
                       !fileSegment.Contains('\\', StringComparison.Ordinal) &&
                       !fileSegment.Contains("..", StringComparison.Ordinal);
            });
    }
}

public class AlbumMedia : IHasAssociatedFiles
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    public string AddedByUserId { get; set; } = string.Empty;
    public string? AddedByGuestSessionId { get; set; }
    public string? AddedByGuestName { get; set; }
    public string? AddedByShareLinkId { get; set; }
    public bool HasServerThumbnail { get; set; }

    [JsonIgnore]
    public bool IsGuestUpload => !string.IsNullOrWhiteSpace(AddedByGuestSessionId);
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public double? DurationSeconds { get; set; }
    public string? EncryptedMetadata { get; set; }
    public AlbumMediaMetadata? Metadata { get; set; }

    [JsonIgnore]
    public bool CanUseServerThumbnail =>
        HasServerThumbnail || Spokes_Server.Core.Helpers.FileHelper.CanSelfHealThumbnail(FilePath);

    [JsonIgnore]
    public string ThumbnailUrl =>
        Spokes_Server.Core.Helpers.FileHelper.BuildThumbnailUrl(FilePath, CanUseServerThumbnail);

    public IEnumerable<string> GetAssociatedFilePaths()
    {
        if (!string.IsNullOrWhiteSpace(FilePath)) yield return FilePath;
    }
}

public class AlbumMediaMetadata
{
    public string? Title { get; set; }
    public string? Caption { get; set; }
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public string? LensModel { get; set; }
    public string? FocalLength { get; set; }
    public string? Aperture { get; set; }
    public string? ShutterSpeed { get; set; }
    public int? Iso { get; set; }
    public DateTime? DateTakenUtc { get; set; }
    public DateTime? CaptionUpdatedAtUtc { get; set; }
    public string? CaptionUpdatedByUserId { get; set; }

    [JsonIgnore]
    public bool HasTitleOrCaption =>
        !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Caption);

    [JsonIgnore]
    public bool HasCameraMetadata =>
        !string.IsNullOrWhiteSpace(CameraMake) ||
        !string.IsNullOrWhiteSpace(CameraModel) ||
        !string.IsNullOrWhiteSpace(LensModel) ||
        !string.IsNullOrWhiteSpace(FocalLength) ||
        !string.IsNullOrWhiteSpace(Aperture) ||
        !string.IsNullOrWhiteSpace(ShutterSpeed) ||
        Iso.HasValue ||
        DateTakenUtc.HasValue;

    [JsonIgnore]
    public bool HasAnyContent => HasTitleOrCaption || HasCameraMetadata;

    public string? FormatCameraSummary()
    {
        var make = CameraMake?.Trim();
        var model = CameraModel?.Trim();
        if (string.IsNullOrEmpty(make) && string.IsNullOrEmpty(model))
        {
            return null;
        }
        if (string.IsNullOrEmpty(make)) return model;
        if (string.IsNullOrEmpty(model)) return make;
        // Avoid duplicating manufacturer name when model already starts with make (e.g. "Canon" + "Canon EOS R5")
        if (model.StartsWith(make, StringComparison.OrdinalIgnoreCase))
        {
            return model;
        }
        return $"{make} {model}";
    }

    public string? FormatExposureSummary()
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(FocalLength)) parts.Add(FocalLength.Trim());
        if (!string.IsNullOrWhiteSpace(Aperture)) parts.Add(Aperture.Trim());
        if (!string.IsNullOrWhiteSpace(ShutterSpeed)) parts.Add(ShutterSpeed.Trim());
        if (Iso.HasValue && Iso.Value > 0) parts.Add($"ISO {Iso.Value}");
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    public AlbumMediaMetadata Clone() => new()
    {
        Title = Title,
        Caption = Caption,
        CameraMake = CameraMake,
        CameraModel = CameraModel,
        LensModel = LensModel,
        FocalLength = FocalLength,
        Aperture = Aperture,
        ShutterSpeed = ShutterSpeed,
        Iso = Iso,
        DateTakenUtc = DateTakenUtc,
        CaptionUpdatedAtUtc = CaptionUpdatedAtUtc,
        CaptionUpdatedByUserId = CaptionUpdatedByUserId
    };
}

/// <summary>
/// Optional per-album upload compression overrides. Any null property inherits the server-wide
/// default from <see cref="Spokes_Server.Core.Configuration.AlbumConfig"/>.
/// A value of <c>0</c> for dimensions or video bitrate explicitly means Original (no resizing / pass-through).
/// </summary>
public class AlbumQualityOverrides
{
    public int? MobilePhotoMaxDimension { get; set; }
    public int? MobilePhotoQuality { get; set; }
    public int? MobileVideoMaxDimension { get; set; }
    public int? MobileVideoBitrate { get; set; }
    public int? DesktopPhotoMaxDimension { get; set; }
    public int? DesktopPhotoQuality { get; set; }

    [JsonIgnore]
    public bool HasAnyOverride =>
        MobilePhotoMaxDimension.HasValue ||
        MobilePhotoQuality.HasValue ||
        MobileVideoMaxDimension.HasValue ||
        MobileVideoBitrate.HasValue ||
        DesktopPhotoMaxDimension.HasValue ||
        DesktopPhotoQuality.HasValue;

    public Spokes_Server.Core.Configuration.AlbumConfig ResolveEffective(Spokes_Server.Core.Configuration.AlbumConfig? serverDefaults)
    {
        var defaults = serverDefaults ?? new Spokes_Server.Core.Configuration.AlbumConfig();
        return new Spokes_Server.Core.Configuration.AlbumConfig
        {
            Enabled = defaults.Enabled,
            MobilePhotoMaxDimension = MobilePhotoMaxDimension ?? defaults.MobilePhotoMaxDimension,
            MobilePhotoQuality = MobilePhotoQuality ?? defaults.MobilePhotoQuality,
            MobileVideoMaxDimension = MobileVideoMaxDimension ?? defaults.MobileVideoMaxDimension,
            MobileVideoBitrate = MobileVideoBitrate ?? defaults.MobileVideoBitrate,
            DesktopPhotoMaxDimension = DesktopPhotoMaxDimension ?? defaults.DesktopPhotoMaxDimension,
            DesktopPhotoQuality = DesktopPhotoQuality ?? defaults.DesktopPhotoQuality
        };
    }

    public AlbumQualityOverrides Clone() => new()
    {
        MobilePhotoMaxDimension = MobilePhotoMaxDimension,
        MobilePhotoQuality = MobilePhotoQuality,
        MobileVideoMaxDimension = MobileVideoMaxDimension,
        MobileVideoBitrate = MobileVideoBitrate,
        DesktopPhotoMaxDimension = DesktopPhotoMaxDimension,
        DesktopPhotoQuality = DesktopPhotoQuality
    };
}
