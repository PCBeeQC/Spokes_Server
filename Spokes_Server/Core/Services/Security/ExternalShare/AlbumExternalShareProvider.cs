using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Security.ExternalShare;

/// <summary>
/// Modular <see cref="IExternalShareResourceProvider"/> for <c>ResourceType == "album"</c>.
/// Supports two-phase "Disposable Camera" Event Albums (Collecting -> Published on the same link)
/// as well as direct Published Gallery links, with share-scoped encrypted album key wrapping.
/// </summary>
public sealed class AlbumExternalShareProvider : IExternalShareResourceProvider
{
    private static readonly TimeSpan AlbumGuestSessionDuration = TimeSpan.FromDays(30);

    private readonly AlbumRepository _albums;
    private readonly EmployeeRepository _employees;
    private readonly Spokes_Server.Core.Data.Repositories.Core.ExternalShareLinkRepository? _shareLinks;
    private readonly EncryptionService _encryptionService;
    private readonly ServerEscrowService? _escrowService;
    private readonly ICryptoService? _cryptoService;

    public AlbumExternalShareProvider(
        Database db,
        EncryptionService encryptionService,
        ServerEscrowService? escrowService = null,
        ICryptoService? cryptoService = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _albums = db.Albums ?? throw new ArgumentNullException(nameof(db));
        _employees = db.Employees ?? throw new ArgumentNullException(nameof(db));
        _shareLinks = db.ExternalShareLinks;
        _encryptionService = encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));
        _escrowService = escrowService;
        _cryptoService = cryptoService;
    }

    public string ResourceType => ExternalShareCapabilities.ResourceTypeAlbum;

    public string SettingsToggleTitle => "Allow External Album & Event Links";

    public string SettingsToggleDescription =>
        "Allow album owners to create QR-enabled Event Upload links (hidden until published) and external Published Gallery links.";

    public TimeSpan GetGuestSessionDuration(ExternalShareLink grant) => AlbumGuestSessionDuration;

    public bool IsShareEnabled(CompanyProfile profile, JsonObject? settings)
    {
        if (profile == null || !profile.ExternalShare.Enabled || !profile.Albums.Enabled)
        {
            return false;
        }

        // Default to enabled when upgrading an existing company.json that predates the "album" key,
        // while strictly honoring an explicit admin opt-out (false).
        if (profile.ExternalShare.EnabledResourceTypes != null &&
            profile.ExternalShare.EnabledResourceTypes.TryGetValue(ResourceType, out var enabled))
        {
            return enabled;
        }

        return true;
    }

    /// <summary>
    /// Wraps a plaintext album AES key using server master-key AES-256-GCM (<see cref="EncryptionService"/>)
    /// for storage inside <see cref="AlbumShareSettings.EncryptedAlbumKey"/>.
    /// </summary>
    public string? WrapAlbumKeyForShare(string? plainAlbumKey)
    {
        if (string.IsNullOrWhiteSpace(plainAlbumKey))
        {
            return null;
        }

        return _encryptionService.Encrypt(plainAlbumKey);
    }

    /// <summary>
    /// Resolves the plaintext album AES key for an active share link.
    /// Returns <c>null</c> for unencrypted albums or if decryption fails.
    /// </summary>
    public string? TryResolvePlainAlbumKey(Album album, ExternalShareLink grant)
    {
        if (album == null || !album.IsEncrypted)
        {
            return null;
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!string.IsNullOrWhiteSpace(settings.EncryptedAlbumKey))
        {
            try
            {
                var plain = _encryptionService.Decrypt(settings.EncryptedAlbumKey);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    return plain;
                }
            }
            catch
            {
                // Fall through to escrow fallback if available
            }
        }

        if (_escrowService is { IsEscrowAvailable: true } &&
            !string.IsNullOrEmpty(_escrowService.DecryptedEscrowPrivateKey) &&
            _cryptoService != null &&
            album.EncryptedAlbumKeys.TryGetValue("Escrow", out var escrowCipherKey))
        {
            try
            {
                return _cryptoService.DecryptRsa(escrowCipherKey, _escrowService.DecryptedEscrowPrivateKey);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    public SpokesResult ValidateCreateGrant(
        Employee creator,
        string resourceId,
        IReadOnlySet<string> capabilities,
        JsonObject settings,
        bool isShortCode,
        bool hasPasscode)
    {
        if (!capabilities.Contains(ExternalShareCapabilities.Album.View) &&
            !capabilities.Contains(ExternalShareCapabilities.Album.Upload))
        {
            return SpokesResult.Failure("Album share links must grant album:upload or album:view.", "INVALID_CAPABILITIES");
        }

        if (isShortCode && !hasPasscode)
        {
            return SpokesResult.Failure("Short code album links require a passcode.", "SHORT_CODE_REQUIRES_PASSCODE");
        }

        if (!creator.HasEffectivePermission(AppPermissions.Albums.View, allowSuspended: false))
        {
            return SpokesResult.Failure("You do not have permission to share albums.", "FORBIDDEN");
        }

        var album = _albums.GetById(resourceId);
        if (album == null)
        {
            return SpokesResult.Failure("Album not found.", "NOT_FOUND");
        }

        if (!string.Equals(album.OwnerId, creator.Id, StringComparison.Ordinal))
        {
            return SpokesResult.Failure("Only the album owner can create external links for this album.", "FORBIDDEN");
        }

        var tempLink = new ExternalShareLink { Settings = settings ?? new JsonObject() };
        var albumSettings = tempLink.GetSettings<AlbumShareSettings>();
        if (albumSettings.MaxGuestUploads is <= 0)
        {
            albumSettings.MaxGuestUploads = null;
            tempLink.SetSettings(albumSettings);
            SyncJsonObject(settings, tempLink.Settings);
        }

        if (album.IsEncrypted)
        {
            var resolvedKey = TryResolvePlainAlbumKey(album, tempLink);
            if (string.IsNullOrWhiteSpace(resolvedKey))
            {
                return SpokesResult.Failure(
                    "Unlock your Secure Vault before creating an external share link for an encrypted album.",
                    "ALBUM_KEY_REQUIRED");
            }
        }

        return SpokesResult.Success();
    }

    public bool IsCreatorStillAuthorized(ExternalShareLink grant, Employee creator)
    {
        if (!creator.HasEffectivePermission(AppPermissions.Albums.View, allowSuspended: false))
        {
            return false;
        }

        var album = _albums.GetById(grant.ResourceId);
        return album != null && string.Equals(album.OwnerId, creator.Id, StringComparison.Ordinal);
    }

    public bool CanViewGrant(ExternalShareLink grant, Employee actor)
    {
        var album = _albums.GetById(grant.ResourceId);
        if (album == null) return false;
        return string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal) ||
               string.Equals(album.OwnerId, actor.Id, StringComparison.Ordinal);
    }

    public bool CanRevokeGrant(ExternalShareLink grant, Employee actor)
    {
        var album = _albums.GetById(grant.ResourceId);
        return string.Equals(grant.CreatedByEmployeeId, actor.Id, StringComparison.Ordinal) ||
               (album != null && string.Equals(album.OwnerId, actor.Id, StringComparison.Ordinal));
    }

    public bool AuthorizeAccess(
        ExternalShareLink grant,
        ExternalGuestSession session,
        string targetResourceType,
        string targetResourceId,
        string requiredCapability)
    {
        if (!IExternalShareResourceProvider.MatchesGrantTargetAndCapability(grant, ResourceType, targetResourceType, targetResourceId, requiredCapability))
        {
            return false;
        }

        var album = _albums.GetById(grant.ResourceId);
        if (album == null)
        {
            return false;
        }

        if (string.Equals(requiredCapability, ExternalShareCapabilities.Album.Upload, StringComparison.OrdinalIgnoreCase))
        {
            var settings = grant.GetSettings<AlbumShareSettings>();
            if (!settings.AllowsGuestUploads)
            {
                return false;
            }
        }

        return true;
    }

    public Task<PublicShareLandingDto?> BuildLandingInfoAsync(
        ExternalShareLink grant,
        Employee? authenticatedMember,
        CancellationToken cancellationToken = default)
    {
        var album = _albums.GetById(grant.ResourceId);
        if (album == null)
        {
            return Task.FromResult<PublicShareLandingDto?>(null);
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        var host = _employees.GetById(album.OwnerId) ?? _employees.GetById(grant.CreatedByEmployeeId);

        string? memberFastPath = authenticatedMember is { IsActiveUnsuspended: true }
            ? $"/albums/event/{grant.Id}"
            : null;

        var subtitle = !string.IsNullOrWhiteSpace(settings.WelcomeMessage)
            ? settings.WelcomeMessage.Trim()
            : (settings.IsPublished
                ? "Browse and download photos from this album."
                : "Upload your photos & videos — the full album will be revealed once published by the host.");

        return Task.FromResult<PublicShareLandingDto?>(new PublicShareLandingDto
        {
            ShareId = grant.Id,
            ResourceType = ResourceType,
            Title = string.IsNullOrWhiteSpace(album.Title) ? "Shared Album" : album.Title,
            Subtitle = subtitle,
            HostDisplayName = host?.FullName ?? string.Empty,
            IsChannelInvite = false,
            RequiresPasscode = grant.HasPasscode,
            RequiresLobby = false,
            DestinationPath = $"/s/app/album/{grant.Id}",
            MemberFastPathUrl = memberFastPath,
            AllowGuestDisplayNameInput = settings.AllowsGuestUploads,
            PrimaryActionLabel = settings.IsPublished ? "Open Album" : "Start Uploading",
            EventStatusBadge = settings.IsPublished ? "Published Album" : "Event Photo Drop"
        });
    }

    public Task OnGrantRevokedAsync(ExternalShareLink grant, CancellationToken cancellationToken = default)
    {
        if (grant != null)
        {
            var settings = grant.GetSettings<AlbumShareSettings>();
            if (!string.IsNullOrWhiteSpace(settings.EncryptedAlbumKey))
            {
                settings.EncryptedAlbumKey = null;
                grant.SetSettings(settings);
                _shareLinks?.Save(grant);
            }
        }
        return Task.CompletedTask;
    }

    public Task OnGuestSessionRevokedAsync(
        ExternalShareLink grant,
        ExternalGuestSession session,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    private static void SyncJsonObject(JsonObject? target, JsonObject source)
    {
        if (target == null) return;
        target.Clear();
        foreach (var kvp in source)
        {
            target[kvp.Key] = kvp.Value?.DeepClone();
        }
    }
}
