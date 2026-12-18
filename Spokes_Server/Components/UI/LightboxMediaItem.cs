namespace Spokes_Server.Components.UI;

using System.Text.Json.Serialization;

public sealed record LightboxCaptionSaveRequest(
    string MediaId,
    string? Title,
    string? Caption);

public class LightboxMediaItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public DateTime? AddedAt { get; set; }
    public long FileSizeBytes { get; set; }
    public bool HasServerThumbnail { get; set; }
    public bool IsEncrypted { get; set; }

    // Optional caption & photographer metadata (populated by Albums; omitted by Chat)
    public string? Title { get; set; }
    public string? Caption { get; set; }
    public bool CanEditCaption { get; set; }
    public string? AddedByName { get; set; }
    public string? AddedByAvatarUrl { get; set; }
    public string? AddedByInitials { get; set; }
    public string? AddedByColor { get; set; }
    public bool IsAddedByGuest { get; set; }
    public bool IsAddedByCurrentUser { get; set; }
    public string? CaptionUpdatedByName { get; set; }
    public DateTime? CaptionUpdatedAtUtc { get; set; }
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public double? DurationSeconds { get; set; }
    public string? CameraSummary { get; set; }
    public string? LensModel { get; set; }
    public string? ExposureSummary { get; set; }
    public DateTime? DateTakenUtc { get; set; }

    [JsonIgnore]
    public bool HasTitleOrCaption =>
        !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Caption);

    [JsonIgnore]
    public bool HasCameraMetadata =>
        !string.IsNullOrWhiteSpace(CameraSummary) ||
        !string.IsNullOrWhiteSpace(LensModel) ||
        !string.IsNullOrWhiteSpace(ExposureSummary) ||
        DateTakenUtc.HasValue;

    public string? ThumbnailUrlOverride { get; set; }

    [JsonIgnore]
    public string ThumbnailUrl =>
        !string.IsNullOrWhiteSpace(ThumbnailUrlOverride)
            ? ThumbnailUrlOverride
            : Spokes_Server.Core.Helpers.FileHelper.BuildThumbnailUrl(FilePath, HasServerThumbnail);
}
