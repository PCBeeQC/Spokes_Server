using System.Collections.Concurrent;
using System.IO;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Result of resolving an album's decryption key for a specific user.
/// Distinguishes keys obtained via the user's personal Secure Vault (<see cref="RequiresPersonalVault"/> = true)
/// from keys decrypted via server escrow / ServerMaster (or unencrypted albums) where no personal vault cookie is needed.
/// </summary>
public readonly record struct AlbumKeyResolution(string? PlainAlbumKey, bool RequiresPersonalVault);

public class AlbumService
{
    public const int AlbumSuggestionMediaThreshold = 4;
    public const int SameDayAlbumSuggestionMediaThreshold = 2;

    public static int GetAlbumSuggestionThreshold(bool hasSameDayAlbum) =>
        hasSameDayAlbum ? SameDayAlbumSuggestionMediaThreshold : AlbumSuggestionMediaThreshold;

    private readonly AlbumRepository _albums;
    private readonly ChatChannelRepository _channels;
    private readonly ICryptoService _crypto;
    private readonly ServerEscrowService _escrowService;
    private readonly EmployeeRepository _employees;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly FileTokenService? _fileTokenService;
    private readonly IFileService? _fileService;
    private readonly ChatMessageRepository? _chatMessages;
    private readonly ExternalShareService? _externalShareService;
    private readonly IUserPrivacyService? _privacyService;
    private readonly ILogger<AlbumService>? _logger;
    private readonly ConcurrentDictionary<string, object> _albumLocks = new();

    private object GetAlbumLock(string albumId) => _albumLocks.GetOrAdd(albumId, _ => new object());

    public event Action<string>? OnAlbumUpdated;

    public AlbumService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        ICryptoService crypto,
        ServerEscrowService escrowService,
        IChatAuthorizationService chatAuth,
        ILogger<AlbumService>? logger = null,
        FileTokenService? fileTokenService = null,
        IFileService? fileService = null,
        ExternalShareService? externalShareService = null,
        IUserPrivacyService? privacyService = null)
    {
        ArgumentNullException.ThrowIfNull(communicationContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(escrowService);
        ArgumentNullException.ThrowIfNull(chatAuth);

        _albums = communicationContext.Albums ?? throw new ArgumentNullException(nameof(communicationContext));
        _channels = communicationContext.ChatChannels ?? throw new ArgumentNullException(nameof(communicationContext));
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _crypto = crypto;
        _escrowService = escrowService;
        _chatAuth = chatAuth;
        _logger = logger;
        _fileTokenService = fileTokenService;
        _fileService = fileService;
        _externalShareService = externalShareService;
        _privacyService = privacyService;
        _chatMessages = communicationContext.ChatMessages;
    }

    private static bool IsWritableAlbumUser(Employee? employee) =>
        employee != null
        && !string.IsNullOrWhiteSpace(employee.Id)
        && employee.IsActive
        && !employee.IsSuspended
        && !employee.IsBanned
        && employee.HasPermission(AppPermissions.Albums.View);

    private static bool IsAlbumOwner(Album album, string userId) =>
        string.Equals(album.OwnerId, userId, StringComparison.Ordinal);

    private static bool IsAlbumContributor(Album album, string userId) =>
        album.ContributorUserIds != null && album.ContributorUserIds.Contains(userId);

    private static bool CanDeleteMediaCore(Album album, AlbumMedia media, Employee caller) =>
        IsAlbumOwner(album, caller.Id)
        || (IsAlbumContributor(album, caller.Id)
            && !string.IsNullOrEmpty(media.AddedByUserId)
            && string.Equals(media.AddedByUserId, caller.Id, StringComparison.Ordinal));

    private static bool CanEditMediaCaptionCore(Album album, AlbumMedia media, Employee caller) =>
        IsAlbumOwner(album, caller.Id)
        || (IsAlbumContributor(album, caller.Id)
            && ((album.CaptionRestrictedContributorIds == null || !album.CaptionRestrictedContributorIds.Contains(caller.Id))
                || (!string.IsNullOrEmpty(media.AddedByUserId)
                    && string.Equals(media.AddedByUserId, caller.Id, StringComparison.Ordinal))));

    private bool IsCallerWriteBlocked(string? userId)
    {
        if (string.IsNullOrEmpty(userId))
        {
            return true;
        }

        return !IsWritableAlbumUser(_employees.GetById(userId));
    }

    public virtual bool CanUserDeleteMedia(Album? album, AlbumMedia? media, Employee? user) =>
        album != null
        && media != null
        && IsWritableAlbumUser(user)
        && CanDeleteMediaCore(album, media, user!);

    public virtual bool CanUserDeleteAnyMedia(Album? album, Employee? user) =>
        album?.Media is { Count: > 0 }
        && IsWritableAlbumUser(user)
        && album.Media.Any(m => CanDeleteMediaCore(album, m, user!));

    public virtual bool CanUserEditMediaCaption(Album? album, AlbumMedia? media, Employee? user) =>
        album != null
        && media != null
        && IsWritableAlbumUser(user)
        && CanEditMediaCaptionCore(album, media, user!);

    private bool CanUserReadSharedChannel(ChatChannel channel, string userId, Employee? user)
    {
        if (channel == null || string.IsNullOrEmpty(userId))
        {
            return false;
        }

        var resolvedUser = user ?? _employees.GetById(userId);
        return resolvedUser != null && _chatAuth.CanUserAccessChannel(channel, resolvedUser);
    }

    private bool CanUserPostToSharedChannel(ChatChannel channel, string userId, Employee? user)
    {
        if (channel == null || channel.IsArchived || string.IsNullOrEmpty(userId))
        {
            return false;
        }

        var resolvedUser = user ?? _employees.GetById(userId);
        return resolvedUser != null
            && _chatAuth.CanUserAccessChannel(channel, resolvedUser)
            && _chatAuth.CanUserPostToChannel(channel, resolvedUser);
    }

    public virtual bool CanUserDecryptAlbum(Album? album, Employee? user)
    {
        if (album == null || user == null || !user.IsActiveUnsuspended)
        {
            return false;
        }

        if (!CanUserViewAlbum(album, user.Id))
        {
            return false;
        }

        if (!album.IsEncrypted)
        {
            return true;
        }

        if (album.EncryptedAlbumKeys.ContainsKey(user.Id))
        {
            return true;
        }

        bool userHasVault = !string.IsNullOrEmpty(user.PublicKey) || user.HasVaultPassword;
        if (album.SharedWithChannelIds != null)
        {
            foreach (var channelId in album.SharedWithChannelIds)
            {
                if (!album.EncryptedAlbumKeys.ContainsKey($"Channel_{channelId}"))
                {
                    continue;
                }

                var channel = _channels.GetById(channelId);
                if (channel == null || !CanUserReadSharedChannel(channel, user.Id, user))
                {
                    continue;
                }

                if (channel.HasAnyEpochKey(user.Id) ||
                    (!userHasVault && channel.GetAllEncryptedKeysForOwner("ServerMaster").Any(_escrowService.CanDecryptEscrowCiphertext)))
                {
                    return true;
                }
            }
        }

        var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
        bool ownerHasVault = owner != null && (!string.IsNullOrEmpty(owner.PublicKey) || owner.HasVaultPassword);
        bool allowEscrowFallback = !ownerHasVault || HasUnencryptedSharedChannel(album);

        return allowEscrowFallback && CanDecryptAlbumEscrow(album);
    }

    public virtual bool CanDecryptAlbumEscrow(Album? album)
    {
        if (album is not { IsEncrypted: true } || !_escrowService.IsEscrowAvailable)
        {
            return false;
        }

        return album.EncryptedAlbumKeys.TryGetValue("Escrow", out var escrowCipherKey) &&
               _escrowService.CanDecryptEscrowCiphertext(escrowCipherKey);
    }

    public virtual bool NeedsEscrowRepair(Album? album)
    {
        if (album is not { IsEncrypted: true } || !_escrowService.IsEscrowAvailable)
        {
            return false;
        }

        var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
        bool ownerHasPublicKey = owner != null && !string.IsNullOrEmpty(owner.PublicKey);
        bool requiresEscrow = !ownerHasPublicKey || HasUnencryptedSharedChannel(album);
        return requiresEscrow && !CanDecryptAlbumEscrow(album);
    }

    public virtual bool IsUserMissingAlbumUnlockKey(Album? album, Employee? user)
    {
        if (album is not { IsEncrypted: true } || user is not { HasVaultPassword: true })
        {
            return false;
        }

        if (album.EncryptedAlbumKeys.TryGetValue(user.Id, out var userKey) && !string.IsNullOrEmpty(userKey))
        {
            return false;
        }

        if (CanDecryptAlbumEscrow(album))
        {
            var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
            bool ownerHasVault = owner != null && (!string.IsNullOrEmpty(owner.PublicKey) || owner.HasVaultPassword);
            bool allowEscrowFallback = !ownerHasVault || HasUnencryptedSharedChannel(album);
            if (allowEscrowFallback)
            {
                return false;
            }
        }

        if (album.SharedWithChannelIds != null)
        {
            foreach (var channelId in album.SharedWithChannelIds)
            {
                if (!album.EncryptedAlbumKeys.ContainsKey($"Channel_{channelId}"))
                {
                    continue;
                }

                var channel = _channels.GetById(channelId);
                if (channel != null && channel.HasAnyEpochKey(user.Id))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public virtual bool CanUserViewAlbum(string? albumId, string? userId)
    {
        if (string.IsNullOrEmpty(albumId) || string.IsNullOrEmpty(userId))
        {
            return false;
        }

        var album = _albums.GetById(albumId);
        return CanUserViewAlbum(album, userId);
    }

    public virtual bool CanUserViewAlbum(Album? album, string? userId)
    {
        if (album == null || string.IsNullOrEmpty(userId))
        {
            return false;
        }

        var user = _employees.GetById(userId);
        if (user == null ||
            !user.IsActive ||
            user.IsBanned ||
            !user.HasEffectivePermission(AppPermissions.Albums.View, allowSuspended: true))
        {
            return false;
        }

        if (string.Equals(album.OwnerId, userId, StringComparison.OrdinalIgnoreCase) ||
            (album.ContributorUserIds != null && album.ContributorUserIds.Contains(userId)))
        {
            return true;
        }

        if (!user.HasEffectivePermission(AppPermissions.Chat.Use, allowSuspended: true))
        {
            return false;
        }

        if (album.SharedWithChannelIds != null)
        {
            foreach (var channelId in album.SharedWithChannelIds)
            {
                var channel = _channels.GetById(channelId);
                if (channel != null && CanUserReadSharedChannel(channel, userId, user))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public SpokesResult<Album> CreateAlbum(Album album, string ownerId)
    {
        if (album == null)
        {
            return SpokesResult<Album>.Failure("Album cannot be null.", "INVALID_ARGUMENT");
        }
        if (string.IsNullOrEmpty(ownerId))
        {
            return SpokesResult<Album>.Failure("OwnerId is required.", "INVALID_ARGUMENT");
        }
        if (IsCallerWriteBlocked(ownerId))
        {
            return SpokesResult<Album>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        album.OwnerId = ownerId;
        album.IsEncrypted = true;
        album.Media = [];

        var plainAlbumKey = _crypto.GenerateAesKeyBase64();
        SyncAlbumEncryptionKeys(album, plainAlbumKey);

        if (album.EncryptedAlbumKeys.Count == 0)
        {
            return SpokesResult<Album>.Failure(
                "Unable to encrypt album. Configure a Secure Vault or server master password before creating albums.",
                "ENCRYPTION_UNAVAILABLE");
        }

        _albums.Save(album);
        OnAlbumUpdated?.Invoke(album.Id);
        return SpokesResult<Album>.Success(album);
    }

    public bool HasUnencryptedSharedChannel(Album album)
    {
        if (album.SharedWithChannelIds == null || album.SharedWithChannelIds.Count == 0)
        {
            return false;
        }

        foreach (var channelId in album.SharedWithChannelIds)
        {
            var channel = _channels.GetById(channelId);
            if (channel != null && !channel.IsEncrypted)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Synchronizes an album's encryption keys with its current ownership, contributors, and channel shares.
    /// Private albums owned by a user with a configured vault are encrypted exclusively with participant/channel keys
    /// and have server Escrow removed immediately. Escrow is only added when the owner has no vault or the album is
    /// shared with at least one unencrypted channel.
    /// </summary>
    public bool SyncAlbumEncryptionKeys(Album album, string? plainAlbumKey = null)
    {
        if (album == null || !album.IsEncrypted)
        {
            return false;
        }

        bool modified = false;

        if (string.IsNullOrEmpty(plainAlbumKey) &&
            album.EncryptedAlbumKeys.TryGetValue("Escrow", out var escrowCipherKey) &&
            _escrowService.TryDecryptEscrowCiphertext(escrowCipherKey, out var decryptedEscrowAlbumKey))
        {
            plainAlbumKey = decryptedEscrowAlbumKey;
        }

        var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
        bool ownerHasPublicKey = owner != null && !string.IsNullOrEmpty(owner.PublicKey);
        bool ownerCanReceiveKeys = ownerHasPublicKey &&
            owner!.IsActiveUnsuspended &&
            !owner.IsBanned &&
            owner.HasPermission(AppPermissions.Albums.View);

        if (!string.IsNullOrEmpty(plainAlbumKey))
        {
            if (ownerCanReceiveKeys && !album.EncryptedAlbumKeys.ContainsKey(album.OwnerId))
            {
                try
                {
                    album.EncryptedAlbumKeys[album.OwnerId] = _crypto.EncryptRsa(plainAlbumKey, owner!.PublicKey!);
                    modified = true;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to encrypt album key for owner {OwnerId} on album {AlbumId}", album.OwnerId, album.Id);
                }
            }

            foreach (var contributorId in album.ContributorUserIds)
            {
                if (string.IsNullOrEmpty(contributorId) || album.EncryptedAlbumKeys.ContainsKey(contributorId))
                {
                    continue;
                }

                var contributor = _employees.GetById(contributorId);
                if (contributor != null &&
                    contributor.IsActiveUnsuspended &&
                    !contributor.IsBanned &&
                    contributor.HasPermission(AppPermissions.Albums.View) &&
                    !string.IsNullOrEmpty(contributor.PublicKey))
                {
                    try
                    {
                        album.EncryptedAlbumKeys[contributorId] = _crypto.EncryptRsa(plainAlbumKey, contributor.PublicKey);
                        modified = true;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Failed to encrypt album key for contributor {ContributorId} on album {AlbumId}", contributorId, album.Id);
                    }
                }
            }
        }

        bool hasUnencryptedChannel = HasUnencryptedSharedChannel(album);
        bool requiresEscrow = !ownerHasPublicKey || hasUnencryptedChannel;

        if (requiresEscrow)
        {
            bool hasExistingEscrow = album.EncryptedAlbumKeys.TryGetValue("Escrow", out var existingEscrow) &&
                                     !string.IsNullOrEmpty(existingEscrow);
            bool escrowValid = hasExistingEscrow && _escrowService.CanDecryptEscrowCiphertext(existingEscrow);

            if (!escrowValid &&
                !string.IsNullOrEmpty(plainAlbumKey) &&
                _escrowService.IsEscrowAvailable &&
                !string.IsNullOrEmpty(_escrowService.EscrowPublicKey))
            {
                try
                {
                    album.EncryptedAlbumKeys["Escrow"] = _crypto.EncryptRsa(plainAlbumKey, _escrowService.EscrowPublicKey);
                    modified = true;
                    if (hasExistingEscrow)
                    {
                        _logger?.LogInformation("Replaced stale/undecryptable Escrow key on album {AlbumId}", album.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to encrypt escrow key on album {AlbumId}", album.Id);
                }
            }
        }
        else if (album.EncryptedAlbumKeys.ContainsKey(album.OwnerId))
        {
            if (album.EncryptedAlbumKeys.Remove("Escrow"))
            {
                modified = true;
            }
        }

        return modified;
    }

    public void ClaimEscrowedAlbumsForUser(string userId)
    {
        if (string.IsNullOrEmpty(userId) || IsCallerWriteBlocked(userId))
        {
            return;
        }

        var userAlbums = _albums.GetAll()
            .Where(a => a.IsEncrypted && (a.OwnerId == userId || a.ContributorUserIds.Contains(userId)))
            .ToList();

        foreach (var album in userAlbums)
        {
            lock (GetAlbumLock(album.Id))
            {
                var currentAlbum = _albums.GetById(album.Id) ?? album;
                if (SyncAlbumEncryptionKeys(currentAlbum))
                {
                    _albums.Save(currentAlbum);
                    OnAlbumUpdated?.Invoke(currentAlbum.Id);
                }
            }
        }
    }

    /// <summary>
    /// Startup / maintenance pass that migrates any legacy private albums still holding a server Escrow key
    /// once their owner has a vault public key. Keeps read-only key resolution (<see cref="GetPlainAlbumKey"/>)
    /// completely side-effect-free while preserving non-breaking upgrades from older server releases.
    /// </summary>
    public void UpgradeLegacyEscrowedAlbums()
    {
        if (!_escrowService.IsEscrowAvailable)
        {
            return;
        }

        var legacyCandidates = _albums.GetAll()
            .Where(a => a.IsEncrypted &&
                        !string.IsNullOrEmpty(a.Id) &&
                        a.EncryptedAlbumKeys.ContainsKey("Escrow") &&
                        !HasUnencryptedSharedChannel(a))
            .ToList();

        foreach (var album in legacyCandidates)
        {
            var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
            if (owner == null || string.IsNullOrEmpty(owner.PublicKey))
            {
                continue;
            }

            lock (GetAlbumLock(album.Id))
            {
                var currentAlbum = _albums.GetById(album.Id) ?? album;
                if (SyncAlbumEncryptionKeys(currentAlbum))
                {
                    _albums.Save(currentAlbum);
                }
            }
        }
    }

    /// <summary>
    /// Single canonical method to check whether an album is locked for a user and resolve its plaintext key if unlocked.
    /// </summary>
    public virtual bool IsAlbumLocked(Album? album, string? currentUserId, string? currentPrivateKey, out string? plainAlbumKey)
    {
        plainAlbumKey = null;
        if (album == null || !album.IsEncrypted)
        {
            return false;
        }

        if (string.IsNullOrEmpty(currentUserId))
        {
            return true;
        }

        plainAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
        return string.IsNullOrEmpty(plainAlbumKey);
    }

    public virtual bool IsAlbumLocked(Album? album, string? currentUserId, string? currentPrivateKey)
        => IsAlbumLocked(album, currentUserId, currentPrivateKey, out _);

    public virtual string? GetPlainAlbumKey(Album album, string currentUserId, string? currentPrivateKey)
        => ResolveAlbumKey(album, currentUserId, currentPrivateKey).PlainAlbumKey;

    /// <summary>
    /// Single canonical resolver for an album's plaintext AES key and whether decrypting it
    /// requires the caller's personal Secure Vault to remain unlocked (as opposed to server Escrow / ServerMaster).
    /// </summary>
    public virtual AlbumKeyResolution ResolveAlbumKey(Album? album, string? currentUserId, string? currentPrivateKey)
    {
        if (album == null || string.IsNullOrEmpty(currentUserId) || !CanUserViewAlbum(album, currentUserId))
        {
            return new AlbumKeyResolution(null, false);
        }

        if (!album.IsEncrypted)
        {
            return new AlbumKeyResolution(null, false);
        }

        var currentUser = _employees.GetById(currentUserId);
        var owner = !string.IsNullOrEmpty(album.OwnerId) ? _employees.GetById(album.OwnerId) : null;
        bool ownerHasVault = owner != null && (!string.IsNullOrEmpty(owner.PublicKey) || owner.HasVaultPassword);
        bool allowEscrowFallback = !ownerHasVault || HasUnencryptedSharedChannel(album);
        bool hasServerEscrowFallback = allowEscrowFallback && CanDecryptAlbumEscrow(album);

        if (!string.IsNullOrEmpty(currentPrivateKey) && album.EncryptedAlbumKeys.TryGetValue(currentUserId, out var cipherUserKey))
        {
            try
            {
                var key = _crypto.DecryptRsa(cipherUserKey, currentPrivateKey);
                return new AlbumKeyResolution(key, RequiresPersonalVault: !hasServerEscrowFallback);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to decrypt album key directly for user {UserId} on album {AlbumId}", currentUserId, album.Id);
            }
        }

        if (!string.IsNullOrEmpty(currentPrivateKey))
        {
            foreach (var channelId in album.SharedWithChannelIds)
            {
                if (album.EncryptedAlbumKeys.TryGetValue($"Channel_{channelId}", out var cipherAlbumKey))
                {
                    var channel = _channels.GetById(channelId);
                    if (channel != null && CanUserReadSharedChannel(channel, currentUserId, currentUser))
                    {
                        foreach (var cipherChannelKey in channel.GetAllEncryptedKeysForOwner(currentUserId))
                        {
                            try
                            {
                                var channelKey = _crypto.DecryptRsa(cipherChannelKey, currentPrivateKey);
                                var key = _crypto.DecryptAes(cipherAlbumKey, channelKey);
                                return new AlbumKeyResolution(key, RequiresPersonalVault: !hasServerEscrowFallback);
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogDebug(ex, "Failed to decrypt album key via channel {ChannelId} for user {UserId} on album {AlbumId}", channelId, currentUserId, album.Id);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            bool userHasVault = currentUser != null && (!string.IsNullOrEmpty(currentUser.PublicKey) || currentUser.HasVaultPassword);
            if (!userHasVault && _escrowService.IsEscrowAvailable && !string.IsNullOrEmpty(_escrowService.DecryptedEscrowPrivateKey))
            {
                foreach (var channelId in album.SharedWithChannelIds)
                {
                    if (album.EncryptedAlbumKeys.TryGetValue($"Channel_{channelId}", out var cipherAlbumKey))
                    {
                        var channel = _channels.GetById(channelId);
                        if (channel != null && CanUserReadSharedChannel(channel, currentUserId, currentUser))
                        {
                            foreach (var serverMasterKey in channel.GetAllEncryptedKeysForOwner("ServerMaster"))
                            {
                                try
                                {
                                    var channelKey = _crypto.DecryptRsa(serverMasterKey, _escrowService.DecryptedEscrowPrivateKey!);
                                    var key = _crypto.DecryptAes(cipherAlbumKey, channelKey);
                                    return new AlbumKeyResolution(key, RequiresPersonalVault: false);
                                }
                                catch (Exception ex)
                                {
                                    _logger?.LogDebug(ex, "Failed to decrypt album key via ServerMaster for channel {ChannelId} on album {AlbumId}", channelId, album.Id);
                                }
                            }
                        }
                    }
                }
            }
        }

        if (hasServerEscrowFallback && album.EncryptedAlbumKeys.TryGetValue("Escrow", out var escrowCipherKey))
        {
            try
            {
                var key = _crypto.DecryptRsa(escrowCipherKey, _escrowService.DecryptedEscrowPrivateKey!);
                return new AlbumKeyResolution(key, RequiresPersonalVault: false);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to decrypt album key via escrow for album {AlbumId}", album.Id);
            }
        }

        return new AlbumKeyResolution(null, false);
    }

    public SpokesResult ShareAlbumWithChannel(string albumId, string currentUserId, string channelId, string? currentPrivateKey)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("ShareAlbumWithChannel failed: album {AlbumId} not found", albumId);
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }

        var channel = _channels.GetById(channelId);
        if (channel == null)
        {
            _logger?.LogWarning("ShareAlbumWithChannel failed: channel {ChannelId} not found", channelId);
            return SpokesResult.Failure($"Channel '{channelId}' not found.", "NOT_FOUND");
        }

        var callerEmployee = _employees.GetById(currentUserId);

        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;

            // Re-mentioning an album in a channel where it is ALREADY shared does not mutate keys or escrow;
            // allow any authorized viewer who has read access to that channel.
            if (album.SharedWithChannelIds.Contains(channelId))
            {
                if (!CanUserViewAlbum(album, currentUserId) || !CanUserReadSharedChannel(channel, currentUserId, callerEmployee))
                {
                    _logger?.LogWarning("ShareAlbumWithChannel failed: user {UserId} cannot access already-shared channel {ChannelId} for album {AlbumId}", currentUserId, channelId, albumId);
                    return SpokesResult.Failure($"User '{currentUserId}' does not have access to channel '{channelId}'.", "FORBIDDEN");
                }

                return SpokesResult.Success();
            }

            // Sharing an album with a NEW channel requires the album owner and posting permission in the target channel.
            if (album.OwnerId != currentUserId)
            {
                _logger?.LogWarning("ShareAlbumWithChannel failed: non-owner {UserId} attempted to share album {AlbumId} with new channel {ChannelId}", currentUserId, albumId, channelId);
                return SpokesResult.Failure($"User '{currentUserId}' is not authorized to share album '{albumId}' with a new channel.", "FORBIDDEN");
            }

            if (!CanUserPostToSharedChannel(channel, currentUserId, callerEmployee))
            {
                _logger?.LogWarning("ShareAlbumWithChannel failed: owner {UserId} is not permitted to post to channel {ChannelId}", currentUserId, channelId);
                return SpokesResult.Failure($"User '{currentUserId}' is not authorized to post to channel '{channelId}'.", "FORBIDDEN");
            }

            if (_privacyService != null &&
                !_privacyService.CanShareContentToChannel(album.SharedWithChannelIds, channelId))
            {
                return SpokesResult.Failure("Cross-silo sharing of albums is disabled in Silo Privacy settings.", "FORBIDDEN");
            }

            var updatedSharedChannels = new HashSet<string>(album.SharedWithChannelIds);
            if (updatedSharedChannels.Add(channelId))
            {
                var plainAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
                if (channel.IsEncrypted)
                {
                    if (string.IsNullOrEmpty(plainAlbumKey))
                    {
                        _logger?.LogError("Failed to share album {AlbumId} with encrypted channel {ChannelId}: could not obtain plain album key for user {UserId}", albumId, channelId, currentUserId);
                        return SpokesResult.Failure($"Cannot share album {albumId} with encrypted channel {channelId}: caller cannot decrypt album key.", "ENCRYPTION_ERROR");
                    }

                    if (string.IsNullOrEmpty(currentPrivateKey) || !channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, currentUserId, out var cipherChannelKey))
                    {
                        _logger?.LogError("Failed to share album {AlbumId} with encrypted channel {ChannelId}: user {UserId} has no channel key or private key is missing", albumId, channelId, currentUserId);
                        return SpokesResult.Failure($"Cannot share album {albumId} with encrypted channel {channelId}: channel key unavailable for user {currentUserId}.", "ENCRYPTION_ERROR");
                    }

                    try
                    {
                        var plainChannelKey = _crypto.DecryptRsa(cipherChannelKey, currentPrivateKey);
                        var encryptedKey = _crypto.EncryptAes(plainAlbumKey, plainChannelKey);
                        album.EncryptedAlbumKeys[$"Channel_{channelId}"] = encryptedKey;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Failed to derive or encrypt album key for channel {ChannelId} on album {AlbumId}", channelId, albumId);
                        return SpokesResult.Failure($"Cryptographic operation failed while sharing album {albumId} with channel {channelId}: {ex.Message}", "ENCRYPTION_ERROR");
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(plainAlbumKey) && album.EncryptedAlbumKeys.Count > 0)
                    {
                        _logger?.LogError("Failed to share album {AlbumId} with unencrypted channel {ChannelId}: could not obtain plain album key for user {UserId}", albumId, channelId, currentUserId);
                        return SpokesResult.Failure($"Cannot share locked album {albumId} with channel {channelId}: caller cannot decrypt album key.", "ENCRYPTION_ERROR");
                    }

                    if (plainAlbumKey != null && _escrowService.IsEscrowAvailable && !string.IsNullOrEmpty(_escrowService.EscrowPublicKey))
                    {
                        try
                        {
                            var encryptedEscrowKey = _crypto.EncryptRsa(plainAlbumKey, _escrowService.EscrowPublicKey);
                            album.EncryptedAlbumKeys["Escrow"] = encryptedEscrowKey;
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogError(ex, "Failed to encrypt escrow key while sharing album {AlbumId} with unencrypted channel {ChannelId}", albumId, channelId);
                            return SpokesResult.Failure($"Cryptographic operation failed while establishing escrow key for album {albumId}: {ex.Message}", "ENCRYPTION_ERROR");
                        }
                    }
                }

                album.SharedWithChannelIds = updatedSharedChannels.ToList();
                album.ChannelSharedAtUtc ??= [];
                album.ChannelSharedAtUtc[channelId] = DateTime.UtcNow;
                SyncAlbumEncryptionKeys(album, plainAlbumKey);
                _albums.Save(album);
                OnAlbumUpdated?.Invoke(albumId);
            }
        }

        return SpokesResult.Success();
    }

    public SpokesResult UnshareAlbumWithChannel(string albumId, string currentUserId, string channelId)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("UnshareAlbumWithChannel failed: album {AlbumId} not found", albumId);
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (album.OwnerId != currentUserId)
        {
            _logger?.LogWarning("UnshareAlbumWithChannel failed: user {UserId} not authorized to unshare album {AlbumId}", currentUserId, albumId);
            return SpokesResult.Failure($"User '{currentUserId}' is not authorized to unshare album '{albumId}'.", "FORBIDDEN");
        }

        return RemoveChannelShareCore(albumId, channelId, currentUserId, album);
    }

    public virtual SpokesResult RemoveChannelShareForScrubbedMentions(string albumId, string channelId)
    {
        if (string.IsNullOrEmpty(albumId) || string.IsNullOrEmpty(channelId))
        {
            return SpokesResult.Failure("Album ID and channel ID are required.", "INVALID_INPUT");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }

        return RemoveChannelShareCore(albumId, channelId, excludeTokenInvalidationUserId: null, album);
    }

    private SpokesResult RemoveChannelShareCore(string albumId, string channelId, string? excludeTokenInvalidationUserId, Album? existingAlbum = null)
    {
        bool removed = false;
        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId) ?? existingAlbum;
            if (album == null)
            {
                return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            var updatedSharedChannels = new HashSet<string>(album.SharedWithChannelIds);
            if (updatedSharedChannels.Remove(channelId))
            {
                removed = true;
                album.EncryptedAlbumKeys.Remove($"Channel_{channelId}");
                album.SharedWithChannelIds = updatedSharedChannels.ToList();
                album.ChannelSharedAtUtc?.Remove(channelId);

                var owner = _employees.GetById(album.OwnerId);
                bool ownerHasPublicKey = owner != null && !string.IsNullOrEmpty(owner.PublicKey);
                if (!HasUnencryptedSharedChannel(album) && ownerHasPublicKey)
                {
                    SyncAlbumEncryptionKeys(album);
                    if (album.EncryptedAlbumKeys.ContainsKey(album.OwnerId))
                    {
                        album.EncryptedAlbumKeys.Remove("Escrow");
                    }
                }

                _albums.Save(album);
                OnAlbumUpdated?.Invoke(albumId);
            }
        }

        if (removed && _fileTokenService != null)
        {
            _fileTokenService.InvalidateContextTokens("albums", albumId);
            var affectedUsers = _chatAuth.GetUsersForChannel(channelId);
            if (affectedUsers != null)
            {
                foreach (var userId in affectedUsers)
                {
                    if (string.IsNullOrEmpty(excludeTokenInvalidationUserId) ||
                        !string.Equals(userId, excludeTokenInvalidationUserId, StringComparison.Ordinal))
                    {
                        _fileTokenService.InvalidateUserEncryptedTokens(userId);
                    }
                }
            }
        }

        return SpokesResult.Success();
    }

    public void ReEvaluateAlbumEncryptionForChannel(string channelId, string newChannelAesKey, string? requestingUserId = null, string? requestingUserPrivateKey = null) =>
        UpdateAlbumsForChannel(channelId, "encryption", currentAlbum =>
        {
            string? plainAlbumKey = null;
            if (_escrowService.IsEscrowAvailable && currentAlbum.EncryptedAlbumKeys.TryGetValue("Escrow", out var escrowCipherKey))
            {
                plainAlbumKey = _crypto.DecryptRsa(escrowCipherKey, _escrowService.DecryptedEscrowPrivateKey!);
            }
            else if (!string.IsNullOrEmpty(requestingUserId) && !string.IsNullOrEmpty(requestingUserPrivateKey))
            {
                plainAlbumKey = GetPlainAlbumKey(currentAlbum, requestingUserId, requestingUserPrivateKey);
            }

            if (string.IsNullOrEmpty(plainAlbumKey))
            {
                return false;
            }

            currentAlbum.EncryptedAlbumKeys[$"Channel_{channelId}"] = _crypto.EncryptAes(plainAlbumKey, newChannelAesKey);
            SyncAlbumEncryptionKeys(currentAlbum, plainAlbumKey);
            return true;
        });

    public void ReEvaluateAlbumDecryptionForChannel(string channelId, string oldChannelAesKey) =>
        UpdateAlbumsForChannel(channelId, "decryption", currentAlbum =>
        {
            string? plainAlbumKey = null;
            if (currentAlbum.EncryptedAlbumKeys.TryGetValue($"Channel_{channelId}", out var cipherAlbumKey))
            {
                plainAlbumKey = _crypto.DecryptAes(cipherAlbumKey, oldChannelAesKey);
                currentAlbum.EncryptedAlbumKeys.Remove($"Channel_{channelId}");
            }

            return SyncAlbumEncryptionKeys(currentAlbum, plainAlbumKey) || plainAlbumKey != null;
        });

    private void UpdateAlbumsForChannel(string channelId, string operationName, Func<Album, bool> updateAlbum)
    {
        var albumsInChannel = _albums.GetAll().Where(a => a.SharedWithChannelIds.Contains(channelId)).ToList();

        foreach (var album in albumsInChannel)
        {
            lock (GetAlbumLock(album.Id))
            {
                var currentAlbum = _albums.GetById(album.Id) ?? album;
                try
                {
                    if (updateAlbum(currentAlbum))
                    {
                        _albums.Save(currentAlbum);
                        OnAlbumUpdated?.Invoke(currentAlbum.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to re-evaluate album {Operation} for channel {ChannelId} on album {AlbumId}", operationName, channelId, album.Id);
                }
            }
        }
    }

    public SpokesResult<List<AlbumMedia>> UpdateContributors(
        string albumId,
        string currentUserId,
        IEnumerable<string> newContributorIds,
        string? currentPrivateKey,
        IEnumerable<string>? captionRestrictedContributorIds = null)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("UpdateContributors failed: album {AlbumId} not found", albumId);
            return SpokesResult<List<AlbumMedia>>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (album.OwnerId != currentUserId)
        {
            _logger?.LogWarning("UpdateContributors failed: user {UserId} is not owner of album {AlbumId}", currentUserId, albumId);
            return SpokesResult<List<AlbumMedia>>.Failure($"User '{currentUserId}' is not authorized to update contributors for album '{albumId}'.", "FORBIDDEN");
        }

        List<AlbumMedia> removedMedia = [];
        List<string> removedContributors = [];
        var owner = _employees.GetById(currentUserId);

        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;
            var existingContributors = new HashSet<string>(album.ContributorUserIds);
            var requestedContributors = new HashSet<string>(newContributorIds);
            var newContributors = new HashSet<string>(StringComparer.Ordinal);

            // Collect channels the album is already shared with to enforce silo intersection on newly added contributors.
            var boundChannelIds = album.SharedWithChannelIds?
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList() ?? [];

            foreach (var candidateId in requestedContributors)
            {
                if (string.IsNullOrWhiteSpace(candidateId)) continue;
                if (existingContributors.Contains(candidateId) || string.Equals(candidateId, currentUserId, StringComparison.Ordinal))
                {
                    newContributors.Add(candidateId);
                    continue;
                }

                var candidate = _employees.GetById(candidateId);
                if (candidate == null || candidate.IsSystem || !candidate.IsActive || candidate.IsBanned)
                {
                    continue;
                }

                if (_privacyService != null && owner != null && !_privacyService.CanDiscoverUser(owner, candidate))
                {
                    return SpokesResult<List<AlbumMedia>>.Failure(
                        "You can only add contributors you can discover.",
                        "FORBIDDEN");
                }

                // When cross-silo sharing is disabled and the album is bound to channels, ensure the new contributor
                // shares at least one silo with all bound channels / DM participants.
                if (_privacyService != null && boundChannelIds.Count > 0 && owner != null && !owner.IsEffectiveAdmin &&
                    !_privacyService.CanUserJoinSharedContent(boundChannelIds, candidate.Id))
                {
                    return SpokesResult<List<AlbumMedia>>.Failure(
                        "Cross-silo sharing of album contributors is disabled in Silo Privacy settings.",
                        "FORBIDDEN");
                }

                newContributors.Add(candidateId);
            }

            foreach (var existing in existingContributors)
            {
                if (!newContributors.Contains(existing))
                    removedContributors.Add(existing);
            }

            var plainAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey);

            if (plainAlbumKey != null)
            {
                foreach (var newId in newContributors)
                {
                    if (!existingContributors.Contains(newId) && !album.EncryptedAlbumKeys.ContainsKey(newId))
                    {
                        var user = _employees.GetById(newId);
                        if (user != null && !string.IsNullOrEmpty(user.PublicKey))
                        {
                            try
                            {
                                album.EncryptedAlbumKeys[newId] = _crypto.EncryptRsa(plainAlbumKey, user.PublicKey);
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogError(ex, "Failed to encrypt album key for contributor {ContributorId} on album {AlbumId}", newId, albumId);
                            }
                        }
                    }
                }
            }

            foreach (var removedId in removedContributors)
            {
                album.EncryptedAlbumKeys.Remove(removedId);
            }

            album.ContributorUserIds = newContributors.ToList();

            if (captionRestrictedContributorIds != null)
            {
                album.CaptionRestrictedContributorIds = captionRestrictedContributorIds
                    .Where(id => !string.IsNullOrWhiteSpace(id) && newContributors.Contains(id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
            else if (album.CaptionRestrictedContributorIds != null && album.CaptionRestrictedContributorIds.Count > 0)
            {
                album.CaptionRestrictedContributorIds = album.CaptionRestrictedContributorIds
                    .Where(id => newContributors.Contains(id))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            if (removedContributors.Any())
            {
                var updatedMedia = album.Media.ToList();
                removedMedia = updatedMedia.Where(m => removedContributors.Contains(m.AddedByUserId)).ToList();
                foreach (var m in removedMedia) updatedMedia.Remove(m);
                album.Media = updatedMedia;
            }

            SyncAlbumEncryptionKeys(album, plainAlbumKey);
            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        if (_fileTokenService != null && removedContributors.Count > 0)
        {
            _fileTokenService.InvalidateContextTokens("albums", albumId);
            foreach (var removedId in removedContributors)
            {
                _fileTokenService.InvalidateUserEncryptedTokens(removedId);
            }
        }

        return SpokesResult<List<AlbumMedia>>.Success(removedMedia);
    }

    public SpokesResult AddMedia(string albumId, string currentUserId, IEnumerable<AlbumMedia> mediaItems, string? plainAlbumKey = null)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("AddMedia failed: album {AlbumId} not found", albumId);
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (album.OwnerId != currentUserId && !album.ContributorUserIds.Contains(currentUserId))
        {
            _logger?.LogWarning("AddMedia failed: user {UserId} not authorized on album {AlbumId}", currentUserId, albumId);
            return SpokesResult.Failure($"User '{currentUserId}' is not authorized to add media to album '{albumId}'.", "FORBIDDEN");
        }

        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;
            if (album.OwnerId != currentUserId && !album.ContributorUserIds.Contains(currentUserId))
            {
                return SpokesResult.Failure($"User '{currentUserId}' is not authorized to add media to album '{albumId}'.", "FORBIDDEN");
            }

            var incoming = (mediaItems ?? Enumerable.Empty<AlbumMedia>()).Where(m => m != null).ToList();
            var existingPaths = new HashSet<string>(
                album.Media.Select(m => (m.FilePath ?? string.Empty).Split('?', '#')[0].Trim()),
                StringComparer.OrdinalIgnoreCase);

            string? resolvedAlbumKey = plainAlbumKey;
            if (album.IsEncrypted && string.IsNullOrEmpty(resolvedAlbumKey) && incoming.Any(i => i.Metadata != null))
            {
                resolvedAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey: null);
            }

            foreach (var item in incoming)
            {
                if (!TryPrepareAlbumMediaItem(album, item, existingPaths, resolvedAlbumKey, out var errorMessage))
                {
                    return SpokesResult.Failure(errorMessage!, "INVALID_MEDIA");
                }

                item.AddedByUserId = currentUserId;
            }

            var updatedMedia = album.Media.ToList();
            updatedMedia.AddRange(incoming);
            album.Media = updatedMedia;
            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult.Success();
    }

    private bool TryPrepareAlbumMediaItem(
        Album album,
        AlbumMedia item,
        HashSet<string> existingPaths,
        string? plainAlbumKey,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(item.FilePath))
        {
            errorMessage = "Invalid album media path.";
            return false;
        }

        string safeName;
        if (_fileService != null)
        {
            if (!_fileService.TryResolveScopedFileName(item.FilePath, "albums", album.Id, out safeName))
            {
                errorMessage = "Media file path must reference a verified file in this album.";
                return false;
            }
        }
        else
        {
            var expectedPrefix = $"/spokesapi/files/albums/{album.Id}/";
            var clean = item.FilePath.Split('?', '#')[0].Trim();
            if (!clean.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Media file path must belong to this album.";
                return false;
            }

            safeName = clean[expectedPrefix.Length..];
            if (string.IsNullOrWhiteSpace(safeName) ||
                safeName.Contains('/', StringComparison.Ordinal) ||
                safeName.Contains('\\', StringComparison.Ordinal) ||
                safeName.Contains("..", StringComparison.Ordinal) ||
                safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !string.Equals(safeName, Path.GetFileName(safeName), StringComparison.Ordinal))
            {
                errorMessage = "Media file path is not a valid single segment.";
                return false;
            }
        }

        var canonicalPath = $"/spokesapi/files/albums/{album.Id}/{safeName}";
        if (!existingPaths.Add(canonicalPath))
        {
            errorMessage = "Duplicate media file path in album.";
            return false;
        }

        item.FilePath = canonicalPath;

        // Sanitize and enforce E2EE parity for any extracted metadata on upload.
        if (item.Metadata != null)
        {
            var sanitized = AlbumMetadataHelper.SanitizeMetadata(item.Metadata, filterExifBoilerplate: true);
            if (album.IsEncrypted)
            {
                item.EncryptedMetadata = sanitized != null && !string.IsNullOrEmpty(plainAlbumKey)
                    ? AlbumMetadataHelper.EncryptMetadata(sanitized, _crypto, plainAlbumKey)
                    : null;
                item.Metadata = null;
            }
            else
            {
                item.Metadata = sanitized;
                item.EncryptedMetadata = null;
            }
        }
        else if (album.IsEncrypted)
        {
            item.Metadata = null;
        }

        return true;
    }

    /// <summary>
    /// Adds guest-uploaded media items to an album, tagging each item with the server-verified
    /// guest session ID, optional sanitized display name, and originating share link ID.
    /// </summary>
    public SpokesResult<List<AlbumMedia>> AddGuestMedia(
        string albumId,
        string guestSessionId,
        string shareLinkId,
        string? guestDisplayName,
        IEnumerable<AlbumMedia> mediaItems,
        string? plainAlbumKey = null)
    {
        if (string.IsNullOrWhiteSpace(albumId) || string.IsNullOrWhiteSpace(guestSessionId) || string.IsNullOrWhiteSpace(shareLinkId))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("Album, guest session, and share link IDs are required.", "INVALID_ARGUMENT");
        }

        var cleanGuestName = ExternalShareService.SanitizeDisplayName(guestDisplayName);
        return AddEventMediaCore(
            albumId,
            shareLinkId,
            mediaItems,
            plainAlbumKey,
            tagItem: item =>
            {
                item.AddedByUserId = string.Empty;
                item.AddedByGuestSessionId = guestSessionId;
                item.AddedByGuestName = string.IsNullOrWhiteSpace(cleanGuestName) ? null : cleanGuestName;
                item.AddedByShareLinkId = shareLinkId;
            });
    }

    /// <summary>
    /// Adds event-album media uploaded by an authenticated Spokes server member via an active Event Album share link,
    /// tagging each item with the member's real <see cref="AlbumMedia.AddedByUserId"/> and the originating share link ID.
    /// </summary>
    public SpokesResult<List<AlbumMedia>> AddMemberEventMedia(
        string albumId,
        string memberUserId,
        string shareLinkId,
        IEnumerable<AlbumMedia> mediaItems,
        string? plainAlbumKey = null)
    {
        if (string.IsNullOrWhiteSpace(albumId) || string.IsNullOrWhiteSpace(memberUserId) || string.IsNullOrWhiteSpace(shareLinkId))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("Album, member user, and share link IDs are required.", "INVALID_ARGUMENT");
        }

        if (IsCallerWriteBlocked(memberUserId))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        return AddEventMediaCore(
            albumId,
            shareLinkId,
            mediaItems,
            plainAlbumKey,
            tagItem: item =>
            {
                item.AddedByUserId = memberUserId;
                item.AddedByGuestSessionId = null;
                item.AddedByGuestName = null;
                item.AddedByShareLinkId = shareLinkId;
            });
    }

    private SpokesResult<List<AlbumMedia>> AddEventMediaCore(
        string albumId,
        string shareLinkId,
        IEnumerable<AlbumMedia> mediaItems,
        string? plainAlbumKey,
        Action<AlbumMedia> tagItem)
    {
        var added = new List<AlbumMedia>();

        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            if (album == null)
            {
                return SpokesResult<List<AlbumMedia>>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            var incoming = (mediaItems ?? Enumerable.Empty<AlbumMedia>()).Where(m => m != null).ToList();
            if (incoming.Count == 0)
            {
                return SpokesResult<List<AlbumMedia>>.Failure("At least one media item is required.", "INVALID_ARGUMENT");
            }

            if (_externalShareService != null)
            {
                var liveGrant = _externalShareService.GetValidShareLinkById(shareLinkId);
                if (liveGrant == null ||
                    !string.Equals(liveGrant.ResourceType, ExternalShareCapabilities.ResourceTypeAlbum, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(liveGrant.ResourceId, album.Id, StringComparison.Ordinal))
                {
                    return SpokesResult<List<AlbumMedia>>.Failure("This share link is invalid, expired, or has been revoked.", "LINK_INVALID");
                }

                var grantSettings = liveGrant.GetSettings<AlbumShareSettings>();
                if (!liveGrant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) ||
                    !grantSettings.AllowsGuestUploads)
                {
                    return SpokesResult<List<AlbumMedia>>.Failure("Uploads are currently closed for this album link.", "UPLOADS_CLOSED");
                }

                if (grantSettings.MaxGuestUploads is > 0)
                {
                    int currentEventCount = album.Media.Count(m => string.Equals(m.AddedByShareLinkId, liveGrant.Id, StringComparison.Ordinal));
                    if (currentEventCount + incoming.Count > grantSettings.MaxGuestUploads.Value)
                    {
                        return SpokesResult<List<AlbumMedia>>.Failure(
                            $"This event link has reached its maximum upload limit ({grantSettings.MaxGuestUploads.Value}).",
                            "UPLOAD_LIMIT_REACHED");
                    }
                }
            }

            var existingPaths = new HashSet<string>(
                album.Media.Select(m => (m.FilePath ?? string.Empty).Split('?', '#')[0].Trim()),
                StringComparer.OrdinalIgnoreCase);

            foreach (var item in incoming)
            {
                if (!TryPrepareAlbumMediaItem(album, item, existingPaths, plainAlbumKey, out var errorMessage))
                {
                    return SpokesResult<List<AlbumMedia>>.Failure(errorMessage!, "INVALID_MEDIA");
                }

                tagItem(item);
                added.Add(item);
            }

            var updatedMedia = album.Media.ToList();
            updatedMedia.AddRange(added);
            album.Media = updatedMedia;
            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult<List<AlbumMedia>>.Success(added);
    }

    /// <summary>
    /// Marks a guest-uploaded video item as having a server thumbnail after thumbnail upload succeeds.
    /// </summary>
    public bool MarkGuestMediaHasThumbnail(string albumId, string guestSessionId, string mediaId)
    {
        if (string.IsNullOrWhiteSpace(albumId) || string.IsNullOrWhiteSpace(guestSessionId) || string.IsNullOrWhiteSpace(mediaId))
        {
            return false;
        }

        return MarkEventMediaHasThumbnailCore(
            albumId,
            mediaId,
            m => string.Equals(m.AddedByGuestSessionId, guestSessionId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Marks a member event-uploaded video item as having a server thumbnail after thumbnail upload succeeds.
    /// </summary>
    public bool MarkMemberEventMediaHasThumbnail(string albumId, string memberUserId, string shareLinkId, string mediaId)
    {
        if (string.IsNullOrWhiteSpace(albumId) ||
            string.IsNullOrWhiteSpace(memberUserId) ||
            string.IsNullOrWhiteSpace(shareLinkId) ||
            string.IsNullOrWhiteSpace(mediaId))
        {
            return false;
        }

        return MarkEventMediaHasThumbnailCore(
            albumId,
            mediaId,
            m => string.Equals(m.AddedByUserId, memberUserId, StringComparison.Ordinal) &&
                 string.Equals(m.AddedByShareLinkId, shareLinkId, StringComparison.Ordinal));
    }

    private bool MarkEventMediaHasThumbnailCore(string albumId, string mediaId, Func<AlbumMedia, bool> isOwner)
    {
        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            var media = album?.Media?.FirstOrDefault(m => string.Equals(m.Id, mediaId, StringComparison.Ordinal));
            if (album == null || media == null || !isOwner(media))
            {
                return false;
            }

            if (!media.HasServerThumbnail)
            {
                media.HasServerThumbnail = true;
                _albums.Save(album);
                OnAlbumUpdated?.Invoke(albumId);
            }

            return true;
        }
    }

    /// <summary>
    /// Removes a single media item uploaded by the exact <paramref name="guestSessionId"/> and deletes
    /// its physical file and thumbnails from disk. Returns NOT_FOUND for any media not owned by that guest session.
    /// </summary>
    public virtual Task<SpokesResult<AlbumMedia>> RemoveGuestMediaAsync(string albumId, string guestSessionId, string mediaId)
    {
        if (string.IsNullOrWhiteSpace(albumId) || string.IsNullOrWhiteSpace(guestSessionId) || string.IsNullOrWhiteSpace(mediaId))
        {
            return Task.FromResult(SpokesResult<AlbumMedia>.Failure("Album, guest session, and media IDs are required.", "INVALID_ARGUMENT"));
        }

        return RemoveEventMediaCoreAsync(
            albumId,
            mediaId,
            m => string.Equals(m.AddedByGuestSessionId, guestSessionId, StringComparison.Ordinal),
            "guest media removal");
    }

    /// <summary>
    /// Removes a single media item uploaded by <paramref name="memberUserId"/> through <paramref name="shareLinkId"/>
    /// and deletes its physical file and thumbnails from disk.
    /// </summary>
    public virtual Task<SpokesResult<AlbumMedia>> RemoveMemberEventMediaAsync(
        string albumId,
        string memberUserId,
        string shareLinkId,
        string mediaId)
    {
        if (string.IsNullOrWhiteSpace(albumId) ||
            string.IsNullOrWhiteSpace(memberUserId) ||
            string.IsNullOrWhiteSpace(shareLinkId) ||
            string.IsNullOrWhiteSpace(mediaId))
        {
            return Task.FromResult(SpokesResult<AlbumMedia>.Failure("Album, member user, share link, and media IDs are required.", "INVALID_ARGUMENT"));
        }

        if (IsCallerWriteBlocked(memberUserId))
        {
            return Task.FromResult(SpokesResult<AlbumMedia>.Failure("User account is suspended or inactive.", "FORBIDDEN"));
        }

        return RemoveEventMediaCoreAsync(
            albumId,
            mediaId,
            m => string.Equals(m.AddedByUserId, memberUserId, StringComparison.Ordinal) &&
                 string.Equals(m.AddedByShareLinkId, shareLinkId, StringComparison.Ordinal),
            "member event media removal");
    }

    private async Task<SpokesResult<AlbumMedia>> RemoveEventMediaCoreAsync(
        string albumId,
        string mediaId,
        Func<AlbumMedia, bool> isOwner,
        string auditReason)
    {
        AlbumMedia? removedItem = null;
        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            if (album == null)
            {
                return SpokesResult<AlbumMedia>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            var item = album.Media.FirstOrDefault(m =>
                string.Equals(m.Id, mediaId, StringComparison.Ordinal) &&
                isOwner(m));
            if (item == null)
            {
                return SpokesResult<AlbumMedia>.Failure("Media item not found.", "NOT_FOUND");
            }

            var updatedMedia = album.Media.ToList();
            updatedMedia.Remove(item);
            album.Media = updatedMedia;
            _albums.Save(album);
            removedItem = item;
        }

        await DeleteAlbumMediaFilesAsync(albumId, [removedItem], auditReason).ConfigureAwait(false);
        OnAlbumUpdated?.Invoke(albumId);
        return SpokesResult<AlbumMedia>.Success(removedItem);
    }

    /// <summary>
    /// Updates per-album upload quality overrides (owner-only). Passing null or an empty override resets to server defaults.
    /// </summary>
    public SpokesResult<AlbumQualityOverrides?> UpdateAlbumQualityOverrides(
        string albumId,
        string currentUserId,
        AlbumQualityOverrides? overrides)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult<AlbumQualityOverrides?>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        if (string.IsNullOrWhiteSpace(albumId))
        {
            return SpokesResult<AlbumQualityOverrides?>.Failure("Album ID is required.", "INVALID_ARGUMENT");
        }

        AlbumQualityOverrides? normalized = overrides is { HasAnyOverride: true } ? NormalizeQualityOverrides(overrides) : null;

        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            if (album == null)
            {
                return SpokesResult<AlbumQualityOverrides?>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            if (!IsAlbumOwner(album, currentUserId))
            {
                return SpokesResult<AlbumQualityOverrides?>.Failure("Only the album owner can change album quality settings.", "FORBIDDEN");
            }

            album.QualityOverrides = normalized;
            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult<AlbumQualityOverrides?>.Success(normalized);
    }

    private static AlbumQualityOverrides? NormalizeQualityOverrides(AlbumQualityOverrides raw)
    {
        var normalized = new AlbumQualityOverrides
        {
            MobilePhotoMaxDimension = raw.MobilePhotoMaxDimension.HasValue ? Math.Max(0, raw.MobilePhotoMaxDimension.Value) : null,
            MobilePhotoQuality = raw.MobilePhotoQuality.HasValue ? Math.Clamp(raw.MobilePhotoQuality.Value, 10, 100) : null,
            MobileVideoMaxDimension = raw.MobileVideoMaxDimension.HasValue ? Math.Max(0, raw.MobileVideoMaxDimension.Value) : null,
            MobileVideoBitrate = raw.MobileVideoBitrate.HasValue ? Math.Max(0, raw.MobileVideoBitrate.Value) : null,
            DesktopPhotoMaxDimension = raw.DesktopPhotoMaxDimension.HasValue ? Math.Max(0, raw.DesktopPhotoMaxDimension.Value) : null,
            DesktopPhotoQuality = raw.DesktopPhotoQuality.HasValue ? Math.Clamp(raw.DesktopPhotoQuality.Value, 10, 100) : null
        };

        return normalized.HasAnyOverride ? normalized : null;
    }

    private async Task DeleteAlbumMediaFilesAsync(string albumId, IEnumerable<AlbumMedia>? mediaItems, string operation)
    {
        if (_fileService == null || mediaItems == null || string.IsNullOrWhiteSpace(albumId))
        {
            return;
        }

        var expectedPrefix = $"/spokesapi/files/albums/{albumId}/";
        foreach (var media in mediaItems)
        {
            if (string.IsNullOrWhiteSpace(media?.FilePath))
            {
                continue;
            }

            var cleanPath = media.FilePath.Split('?', '#')[0].Trim();
            if (!cleanPath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
                cleanPath.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                await _fileService.DeleteAsync(cleanPath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to delete media file {FilePath} during {Operation} for album {AlbumId}", cleanPath, operation, albumId);
            }
        }
    }

    private SpokesResult<List<AlbumMedia>> RemoveMediaCore(
        string albumId,
        string currentUserId,
        IReadOnlyList<string> requestedIds,
        bool requireAllFound)
    {
        var caller = !string.IsNullOrEmpty(currentUserId) ? _employees.GetById(currentUserId) : null;
        if (!IsWritableAlbumUser(caller))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        List<AlbumMedia> removedItems = [];
        bool hadUnauthorizedItem = false;
        string? firstUnauthorizedId = null;

        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            if (album == null)
            {
                _logger?.LogWarning("RemoveMedia failed: album {AlbumId} not found", albumId);
                return SpokesResult<List<AlbumMedia>>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            if (!IsAlbumOwner(album, currentUserId) && !IsAlbumContributor(album, currentUserId))
            {
                _logger?.LogWarning("RemoveMedia failed: user {UserId} not authorized on album {AlbumId}", currentUserId, albumId);
                return SpokesResult<List<AlbumMedia>>.Failure($"User '{currentUserId}' is not authorized to remove media from album '{albumId}'.", "FORBIDDEN");
            }

            var updatedMedia = album.Media?.ToList() ?? [];
            foreach (var mediaId in requestedIds)
            {
                var itemToRemove = updatedMedia.FirstOrDefault(m => string.Equals(m.Id, mediaId, StringComparison.Ordinal));
                if (itemToRemove == null)
                {
                    if (requireAllFound)
                    {
                        _logger?.LogWarning("RemoveMedia failed: media {MediaId} not found in album {AlbumId}", mediaId, albumId);
                        return SpokesResult<List<AlbumMedia>>.Failure($"Media '{mediaId}' not found in album '{albumId}'.", "NOT_FOUND");
                    }
                    continue;
                }

                if (CanDeleteMediaCore(album, itemToRemove, caller!))
                {
                    updatedMedia.Remove(itemToRemove);
                    removedItems.Add(itemToRemove);
                }
                else
                {
                    hadUnauthorizedItem = true;
                    firstUnauthorizedId ??= mediaId;
                }
            }

            if (removedItems.Count > 0)
            {
                album.Media = updatedMedia;
                _albums.Save(album);
            }
        }

        if (removedItems.Count == 0 && hadUnauthorizedItem)
        {
            _logger?.LogWarning("RemoveMedia failed: user {UserId} not authorized to remove media {MediaId} from album {AlbumId}", currentUserId, firstUnauthorizedId, albumId);
            return SpokesResult<List<AlbumMedia>>.Failure(
                requireAllFound && firstUnauthorizedId != null
                    ? $"User '{currentUserId}' is not authorized to remove media '{firstUnauthorizedId}'."
                    : $"User '{currentUserId}' is not authorized to remove the selected media.",
                "FORBIDDEN");
        }

        return SpokesResult<List<AlbumMedia>>.Success(removedItems);
    }

    public virtual async Task<SpokesResult<AlbumMedia>> RemoveMediaAsync(string albumId, string currentUserId, string mediaId)
    {
        if (string.IsNullOrWhiteSpace(albumId))
        {
            return SpokesResult<AlbumMedia>.Failure("Album ID is required.", "INVALID_ARGUMENT");
        }

        if (string.IsNullOrWhiteSpace(mediaId))
        {
            return SpokesResult<AlbumMedia>.Failure("Media ID is required.", "INVALID_ARGUMENT");
        }

        var result = RemoveMediaCore(albumId, currentUserId, [mediaId], requireAllFound: true);
        if (!result.IsSuccess || result.Value == null || result.Value.Count == 0)
        {
            return SpokesResult<AlbumMedia>.Failure(result.ErrorMessage ?? "Failed to remove media.", result.Code);
        }

        var removedItem = result.Value[0];
        await DeleteAlbumMediaFilesAsync(albumId, result.Value, "media removal").ConfigureAwait(false);
        OnAlbumUpdated?.Invoke(albumId);
        return SpokesResult<AlbumMedia>.Success(removedItem);
    }

    public virtual async Task<SpokesResult<List<AlbumMedia>>> RemoveMediaBulkAsync(string albumId, string currentUserId, IEnumerable<string> mediaIds)
    {
        if (string.IsNullOrWhiteSpace(albumId))
        {
            return SpokesResult<List<AlbumMedia>>.Failure("Album ID is required.", "INVALID_ARGUMENT");
        }

        if (mediaIds == null)
        {
            return SpokesResult<List<AlbumMedia>>.Failure("Media IDs are required.", "INVALID_ARGUMENT");
        }

        var requestedIds = mediaIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var result = RemoveMediaCore(albumId, currentUserId, requestedIds, requireAllFound: false);
        if (!result.IsSuccess)
        {
            return result;
        }

        var removedItems = result.Value ?? [];
        if (removedItems.Count > 0)
        {
            await DeleteAlbumMediaFilesAsync(albumId, removedItems, "bulk media removal").ConfigureAwait(false);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult<List<AlbumMedia>>.Success(removedItems);
    }

    public virtual async Task<SpokesResult> DeleteAlbumAsync(string albumId, string currentUserId)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("DeleteAlbum failed: album {AlbumId} not found", albumId);
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (album.OwnerId != currentUserId)
        {
            _logger?.LogWarning("DeleteAlbum failed: user {UserId} is not owner of album {AlbumId}", currentUserId, albumId);
            return SpokesResult.Failure($"User '{currentUserId}' is not authorized to delete album '{albumId}'.", "FORBIDDEN");
        }

        _fileTokenService?.InvalidateContextTokens("albums", albumId);

        if (_externalShareService != null)
        {
            await _externalShareService
                .RevokeAllActiveGrantsForResourceAsync(ExternalShareCapabilities.ResourceTypeAlbum, albumId, "AlbumDeleted")
                .ConfigureAwait(false);
        }

        await DeleteAlbumMediaFilesAsync(albumId, album.Media?.ToList(), "album deletion").ConfigureAwait(false);

        _albums.Delete(albumId);
        _albumLocks.TryRemove(albumId, out _);
        OnAlbumUpdated?.Invoke(albumId);
        return SpokesResult.Success();
    }

    public virtual void RemoveDeletedChannelShares(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        var channelKeyName = $"Channel_{channelId}";
        var affectedAlbumIds = _albums.GetAll()
            .Where(a => a.SharedWithChannelIds.Contains(channelId) || a.EncryptedAlbumKeys.ContainsKey(channelKeyName))
            .Select(a => a.Id)
            .ToList();

        foreach (var albumId in affectedAlbumIds)
        {
            lock (GetAlbumLock(albumId))
            {
                var persisted = _albums.GetById(albumId);
                if (persisted == null)
                {
                    continue;
                }

                bool modified = persisted.SharedWithChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0;
                if (persisted.EncryptedAlbumKeys.Remove(channelKeyName))
                {
                    modified = true;
                }

                if (SyncAlbumEncryptionKeys(persisted))
                {
                    modified = true;
                }

                if (modified)
                {
                    _albums.Save(persisted);
                    OnAlbumUpdated?.Invoke(albumId);
                }
            }
        }
    }

    public SpokesResult RenameAlbum(string albumId, string currentUserId, string newTitle)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        if (string.IsNullOrWhiteSpace(newTitle))
        {
            return SpokesResult.Failure("Album title cannot be empty.", "INVALID_ARGUMENT");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("RenameAlbum failed: album {AlbumId} not found", albumId);
            return SpokesResult.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (album.OwnerId != currentUserId)
        {
            _logger?.LogWarning("RenameAlbum failed: user {UserId} is not owner of album {AlbumId}", currentUserId, albumId);
            return SpokesResult.Failure($"User '{currentUserId}' is not authorized to rename album '{albumId}'.", "FORBIDDEN");
        }

        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;
            album.Title = newTitle.Trim();
            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult.Success();
    }

    public virtual string GetAlbumDescription(Album? album, string? plainAlbumKey) =>
        AlbumMetadataHelper.ResolveAlbumDescription(album, _crypto, plainAlbumKey);

    public virtual AlbumMediaMetadata? GetMediaMetadata(Album? album, AlbumMedia? media, string? plainAlbumKey) =>
        AlbumMetadataHelper.ResolveMediaMetadata(album, media, _crypto, plainAlbumKey);

    public virtual Dictionary<string, AlbumMediaMetadata> DecryptAllMediaMetadata(Album? album, string? plainAlbumKey)
    {
        var result = new Dictionary<string, AlbumMediaMetadata>(StringComparer.Ordinal);
        if (album?.Media == null || album.Media.Count == 0)
        {
            return result;
        }

        foreach (var media in album.Media)
        {
            var meta = AlbumMetadataHelper.ResolveMediaMetadata(album, media, _crypto, plainAlbumKey);
            if (meta != null && meta.HasAnyContent)
            {
                result[media.Id] = meta;
            }
        }

        return result;
    }

    public virtual SpokesResult<string> UpdateAlbumDescription(
        string albumId,
        string currentUserId,
        string? description,
        string? currentPrivateKey = null,
        string? plainAlbumKeyOverride = null)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult<string>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var album = _albums.GetById(albumId);
        if (album == null)
        {
            _logger?.LogWarning("UpdateAlbumDescription failed: album {AlbumId} not found", albumId);
            return SpokesResult<string>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
        }
        if (!IsAlbumOwner(album, currentUserId))
        {
            _logger?.LogWarning("UpdateAlbumDescription failed: user {UserId} is not owner of album {AlbumId}", currentUserId, albumId);
            return SpokesResult<string>.Failure($"User '{currentUserId}' is not authorized to update description for album '{albumId}'.", "FORBIDDEN");
        }

        var cleanDescription = AlbumMetadataHelper.SanitizeText(description, AlbumMetadataHelper.MaxAlbumDescriptionLength, allowNewlines: true) ?? string.Empty;

        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;
            if (!IsAlbumOwner(album, currentUserId))
            {
                return SpokesResult<string>.Failure($"User '{currentUserId}' is not authorized to update description for album '{albumId}'.", "FORBIDDEN");
            }

            if (album.IsEncrypted)
            {
                var plainAlbumKey = !string.IsNullOrEmpty(plainAlbumKeyOverride)
                    ? plainAlbumKeyOverride
                    : GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
                if (string.IsNullOrEmpty(plainAlbumKey))
                {
                    return SpokesResult<string>.Failure("Unlock your vault before editing an encrypted album description.", "ENCRYPTION_ERROR");
                }

                album.EncryptedDescription = string.IsNullOrEmpty(cleanDescription)
                    ? null
                    : _crypto.EncryptAes(cleanDescription, plainAlbumKey);
                album.Description = string.Empty;
            }
            else
            {
                album.Description = cleanDescription;
                album.EncryptedDescription = null;
            }

            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult<string>.Success(cleanDescription);
    }

    public virtual SpokesResult<AlbumMediaMetadata?> UpdateMediaCaption(
        string albumId,
        string currentUserId,
        string mediaId,
        string? title,
        string? caption,
        string? currentPrivateKey = null,
        string? plainAlbumKeyOverride = null)
    {
        if (string.IsNullOrWhiteSpace(albumId) || string.IsNullOrWhiteSpace(mediaId))
        {
            return SpokesResult<AlbumMediaMetadata?>.Failure("Album ID and Media ID are required.", "INVALID_ARGUMENT");
        }

        var caller = !string.IsNullOrEmpty(currentUserId) ? _employees.GetById(currentUserId) : null;
        if (!IsWritableAlbumUser(caller))
        {
            return SpokesResult<AlbumMediaMetadata?>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        var cleanTitle = AlbumMetadataHelper.SanitizeText(title, AlbumMetadataHelper.MaxTitleLength, allowNewlines: false);
        var cleanCaption = AlbumMetadataHelper.SanitizeText(caption, AlbumMetadataHelper.MaxCaptionLength, allowNewlines: true);
        AlbumMediaMetadata? persistedMetadata;

        lock (GetAlbumLock(albumId))
        {
            var album = _albums.GetById(albumId);
            if (album == null)
            {
                return SpokesResult<AlbumMediaMetadata?>.Failure($"Album '{albumId}' not found.", "NOT_FOUND");
            }

            var media = album.Media.FirstOrDefault(m => string.Equals(m.Id, mediaId, StringComparison.Ordinal));
            if (media == null)
            {
                return SpokesResult<AlbumMediaMetadata?>.Failure($"Media '{mediaId}' not found in album '{albumId}'.", "NOT_FOUND");
            }

            if (!CanEditMediaCaptionCore(album, media, caller!))
            {
                _logger?.LogWarning("UpdateMediaCaption failed: user {UserId} not authorized on media {MediaId} in album {AlbumId}", currentUserId, mediaId, albumId);
                return SpokesResult<AlbumMediaMetadata?>.Failure($"User '{currentUserId}' is not authorized to edit captions for this item.", "FORBIDDEN");
            }

            string? plainAlbumKey = null;
            if (album.IsEncrypted)
            {
                plainAlbumKey = !string.IsNullOrEmpty(plainAlbumKeyOverride)
                    ? plainAlbumKeyOverride
                    : GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
                if (string.IsNullOrEmpty(plainAlbumKey))
                {
                    return SpokesResult<AlbumMediaMetadata?>.Failure("Unlock your vault before editing captions on an encrypted album.", "ENCRYPTION_ERROR");
                }
            }

            var existing = AlbumMetadataHelper.ResolveMediaMetadata(album, media, _crypto, plainAlbumKey)?.Clone()
                ?? new AlbumMediaMetadata();

            existing.Title = cleanTitle;
            existing.Caption = cleanCaption;
            if (existing.HasTitleOrCaption)
            {
                existing.CaptionUpdatedAtUtc = DateTime.UtcNow;
                existing.CaptionUpdatedByUserId = currentUserId;
            }
            else
            {
                existing.CaptionUpdatedAtUtc = null;
                existing.CaptionUpdatedByUserId = null;
            }

            persistedMetadata = existing.HasAnyContent ? existing : null;

            if (album.IsEncrypted)
            {
                media.EncryptedMetadata = persistedMetadata != null
                    ? AlbumMetadataHelper.EncryptMetadata(persistedMetadata, _crypto, plainAlbumKey!)
                    : null;
                media.Metadata = null;
            }
            else
            {
                media.Metadata = persistedMetadata;
                media.EncryptedMetadata = null;
            }

            _albums.Save(album);
            OnAlbumUpdated?.Invoke(albumId);
        }

        return SpokesResult<AlbumMediaMetadata?>.Success(persistedMetadata);
    }

    public SpokesResult TrySelfHealContributorKeys(string albumId, string currentUserId, string? currentPrivateKey)
    {
        if (IsCallerWriteBlocked(currentUserId))
            return SpokesResult.Failure("User account is suspended or inactive.", "FORBIDDEN");

        if (string.IsNullOrEmpty(currentPrivateKey))
            return SpokesResult.Failure("Private key required to self-heal keys.", "UNAUTHORIZED");

        var album = _albums.GetById(albumId);
        if (album == null || !album.IsEncrypted)
            return SpokesResult.Success();

        bool isOwner = string.Equals(album.OwnerId, currentUserId, StringComparison.Ordinal);
        bool needsEscrowHeal = NeedsEscrowRepair(album);
        if (!isOwner && !needsEscrowHeal)
            return SpokesResult.Success();

        var missingContributors = isOwner
            ? album.ContributorUserIds
                .Where(cId => !album.EncryptedAlbumKeys.TryGetValue(cId, out var existing) || string.IsNullOrEmpty(existing))
                .ToList()
            : [];

        if (!missingContributors.Any() && !needsEscrowHeal)
            return SpokesResult.Success();

        var plainAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
        if (string.IsNullOrEmpty(plainAlbumKey))
            return SpokesResult.Failure("Cannot derive album key.", "ENCRYPTION_ERROR");

        bool modified = false;
        lock (GetAlbumLock(albumId))
        {
            album = _albums.GetById(albumId) ?? album;
            if (isOwner)
            {
                foreach (var contributorId in missingContributors)
                {
                    if (album.EncryptedAlbumKeys.TryGetValue(contributorId, out var existing) && !string.IsNullOrEmpty(existing)) continue;
                    var contributor = _employees.GetById(contributorId);
                    if (contributor != null && !string.IsNullOrEmpty(contributor.PublicKey))
                    {
                        try
                        {
                            album.EncryptedAlbumKeys[contributorId] = _crypto.EncryptRsa(plainAlbumKey, contributor.PublicKey);
                            modified = true;
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogWarning(ex, "Failed to self-heal album key for contributor {ContributorId} on album {AlbumId}", contributorId, albumId);
                        }
                    }
                }
            }

            if (SyncAlbumEncryptionKeys(album, plainAlbumKey))
            {
                modified = true;
            }

            if (modified)
            {
                _albums.Save(album);
                OnAlbumUpdated?.Invoke(albumId);
            }
        }

        return SpokesResult.Success();
    }

    public virtual List<Album> GetWritableAlbumsForChannel(string? userId, string? channelId, string? currentPrivateKey = null)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(channelId) || IsCallerWriteBlocked(userId))
        {
            return [];
        }

        var caller = _employees.GetById(userId);
        var channel = _channels?.GetById(channelId);
        if (channel == null || channel.IsArchived || !CanUserPostToSharedChannel(channel, userId, caller))
        {
            return [];
        }

        return _albums.GetAll()
            .Where(a =>
                (string.Equals(a.OwnerId, userId, StringComparison.OrdinalIgnoreCase) ||
                 (a.ContributorUserIds.Contains(userId) && a.SharedWithChannelIds.Contains(channelId))) &&
                !IsAlbumLocked(a, userId, currentPrivateKey))
            .OrderByDescending(a => a.CreatedAt)
            .ToList();
    }

    public virtual Album? GetSameDayAlbumForChannel(
        string? userId,
        string? channelId,
        DateTime? localDate = null,
        string? currentPrivateKey = null)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(channelId))
        {
            return null;
        }

        var targetDate = (localDate ?? DateTime.Now).Date;

        return GetWritableAlbumsForChannel(userId, channelId, currentPrivateKey)
            .Where(a => a.SharedWithChannelIds.Contains(channelId))
            .Select(a =>
            {
                DateTime? sharedAtUtc = (a.ChannelSharedAtUtc != null && a.ChannelSharedAtUtc.TryGetValue(channelId, out var ts))
                    ? ts
                    : null;
                bool createdToday = a.CreatedAt.ToLocalTime().Date == targetDate;
                bool sharedToday = sharedAtUtc.HasValue && sharedAtUtc.Value.ToLocalTime().Date == targetDate;
                DateTime activityUtc = sharedAtUtc.HasValue && sharedAtUtc.Value > a.CreatedAt
                    ? sharedAtUtc.Value
                    : a.CreatedAt;
                return (Album: a, MatchesToday: createdToday || sharedToday, ActivityUtc: activityUtc);
            })
            .Where(x => x.MatchesToday)
            .OrderByDescending(x => x.ActivityUtc)
            .Select(x => x.Album)
            .FirstOrDefault();
    }

    public virtual async Task<SpokesResult<Album>> ImportChatAttachmentsToAlbumAsync(
        string currentUserId,
        string channelId,
        IReadOnlyList<ChatAttachment> mediaAttachments,
        string? targetAlbumId,
        string? newAlbumTitle,
        string? currentPrivateKey = null,
        string? plainChannelKey = null,
        bool deleteSourceFiles = true,
        string? sourceMessageId = null)
    {
        if (IsCallerWriteBlocked(currentUserId))
        {
            return SpokesResult<Album>.Failure("User account is suspended or inactive.", "FORBIDDEN");
        }

        if (_fileService == null)
        {
            return SpokesResult<Album>.Failure("File service is not configured on AlbumService.", "INTERNAL_ERROR");
        }

        if (string.IsNullOrWhiteSpace(channelId))
        {
            return SpokesResult<Album>.Failure("ChannelId is required.", "INVALID_ARGUMENT");
        }

        if (mediaAttachments == null || mediaAttachments.Count == 0)
        {
            return SpokesResult<Album>.Failure("At least one media attachment is required.", "INVALID_ARGUMENT");
        }

        var eligibleAttachments = mediaAttachments
            .Where(a => a != null && FileHelper.IsMediaFile(a.FileName, a.ContentType))
            .ToList();

        if (eligibleAttachments.Count == 0)
        {
            return SpokesResult<Album>.Failure("At least one valid photo or video attachment is required.", "INVALID_ARGUMENT");
        }

        var channel = _channels.GetById(channelId);
        if (channel == null)
        {
            return SpokesResult<Album>.Failure($"Channel '{channelId}' not found.", "NOT_FOUND");
        }

        var callerEmployee = _employees.GetById(currentUserId);
        if (!CanUserPostToSharedChannel(channel, currentUserId, callerEmployee))
        {
            return SpokesResult<Album>.Failure("User is not authorized to post to this channel.", "FORBIDDEN");
        }

        if (channel.IsEncrypted)
        {
            if (string.IsNullOrEmpty(plainChannelKey))
            {
                if (string.IsNullOrEmpty(currentPrivateKey))
                {
                    return SpokesResult<Album>.Failure("Vault is locked. Cannot decrypt channel attachments.", "VAULT_LOCKED");
                }

                var fallbackEpoch = eligibleAttachments.FirstOrDefault()?.KeyEpoch ?? channel.CurrentKeyEpoch;
                if (!channel.TryGetEncryptedKeyForEpoch(fallbackEpoch, currentUserId, out var cipherChannelKey) &&
                    !channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, currentUserId, out cipherChannelKey))
                {
                    return SpokesResult<Album>.Failure("Channel key not found for current user.", "KEY_NOT_FOUND");
                }

                try
                {
                    plainChannelKey = _crypto.DecryptRsa(cipherChannelKey, currentPrivateKey);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "ImportChatAttachmentsToAlbumAsync failed: RSA decryption of channel key failed for user {UserId} in channel {ChannelId}", currentUserId, channelId);
                    return SpokesResult<Album>.Failure($"Failed to decrypt channel key: {ex.Message}", "CRYPTO_FAILED");
                }
            }
        }

        Album album;
        bool createdNewAlbum = false;

        if (!string.IsNullOrWhiteSpace(targetAlbumId))
        {
            var existing = _albums.GetById(targetAlbumId);
            if (existing == null)
            {
                return SpokesResult<Album>.Failure($"Album '{targetAlbumId}' not found.", "NOT_FOUND");
            }

            if (existing.OwnerId != currentUserId && !existing.ContributorUserIds.Contains(currentUserId))
            {
                return SpokesResult<Album>.Failure($"User '{currentUserId}' is not authorized to add media to album '{targetAlbumId}'.", "FORBIDDEN");
            }

            album = existing;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(newAlbumTitle))
            {
                return SpokesResult<Album>.Failure("Album title is required when creating a new album.", "INVALID_ARGUMENT");
            }

            var createResult = CreateAlbum(new Album { Title = newAlbumTitle.Trim() }, currentUserId);
            if (!createResult.IsSuccess || createResult.Value == null)
            {
                return createResult;
            }

            album = createResult.Value;
            createdNewAlbum = true;
        }

        var shareResult = ShareAlbumWithChannel(album.Id, currentUserId, channelId, currentPrivateKey);
        if (!shareResult.IsSuccess)
        {
            if (createdNewAlbum)
            {
                _albums.Delete(album.Id);
                _albumLocks.TryRemove(album.Id, out _);
            }

            return SpokesResult<Album>.Failure(shareResult.ErrorMessage ?? "Failed to share album with channel.", shareResult.Code ?? "FORBIDDEN");
        }

        album = _albums.GetById(album.Id) ?? album;
        var plainAlbumKey = GetPlainAlbumKey(album, currentUserId, currentPrivateKey);
        if (string.IsNullOrEmpty(plainAlbumKey))
        {
            if (createdNewAlbum)
            {
                _albums.Delete(album.Id);
                _albumLocks.TryRemove(album.Id, out _);
            }

            return SpokesResult<Album>.Failure("Cannot decrypt album key.", "ENCRYPTION_ERROR");
        }

        var expectedChannelPrefix = $"/spokesapi/files/chat/{channelId}/";
        var importedMedia = new List<AlbumMedia>();
        var migratedSourcePaths = new List<string>();
        var resolvedEpochKeys = new Dictionary<int, string?>();

        foreach (var att in eligibleAttachments)
        {
            if (string.IsNullOrWhiteSpace(att.FilePath))
            {
                continue;
            }

            var normalizedPath = att.FilePath.StartsWith('/') ? att.FilePath : "/" + att.FilePath;
            var qIdx = normalizedPath.IndexOf('?');
            if (qIdx >= 0) normalizedPath = normalizedPath[..qIdx];

            if (normalizedPath.Contains("..", StringComparison.Ordinal) ||
                !normalizedPath.StartsWith(expectedChannelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                _logger?.LogWarning("Rejected invalid or cross-channel attachment path {FilePath} during album import for channel {ChannelId}", att.FilePath, channelId);
                continue;
            }

            var safeName = Path.GetFileName(normalizedPath);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                continue;
            }

            string? attDecryptKey = plainChannelKey;
            if (channel.IsEncrypted && !string.IsNullOrEmpty(currentPrivateKey))
            {
                if (!resolvedEpochKeys.TryGetValue(att.KeyEpoch, out var cachedEpochKey))
                {
                    if (channel.TryGetEncryptedKeyForEpoch(att.KeyEpoch, currentUserId, out var epochCipher))
                    {
                        try
                        {
                            cachedEpochKey = _crypto.DecryptRsa(epochCipher, currentPrivateKey);
                        }
                        catch
                        {
                            cachedEpochKey = null;
                        }
                    }
                    resolvedEpochKeys[att.KeyEpoch] = cachedEpochKey;
                }

                if (!string.IsNullOrEmpty(resolvedEpochKeys[att.KeyEpoch]))
                {
                    attDecryptKey = resolvedEpochKeys[att.KeyEpoch];
                }
            }

            try
            {
                using var sourceStream = _fileService.OpenRead("chat", channelId, safeName, channel.IsEncrypted ? attDecryptKey : null);
                if (sourceStream == null)
                {
                    _logger?.LogWarning("Source chat attachment not found on disk: {FilePath}", normalizedPath);
                    continue;
                }

                var targetFilePath = await _fileService.UploadStreamAsync("albums", album.Id, sourceStream, att.FileName, plainAlbumKey);
                var targetSafeName = Path.GetFileName(targetFilePath);

                bool hasThumb = false;
                if (att.HasServerThumbnail)
                {
                    var sourceThumbName = FileService.GetThumbnailFileName(safeName);
                    using var thumbStream = _fileService.OpenRead("chat", channelId, sourceThumbName, channel.IsEncrypted ? attDecryptKey : null);
                    if (thumbStream != null)
                    {
                        await _fileService.UploadThumbnailAsync("albums", album.Id, thumbStream, targetSafeName, plainAlbumKey);
                        hasThumb = true;
                    }

                    var sourceSmallThumbName = FileService.GetThumbnailFileName(safeName, small: true);
                    using var smallThumbStream = _fileService.OpenRead("chat", channelId, sourceSmallThumbName, channel.IsEncrypted ? attDecryptKey : null);
                    if (smallThumbStream != null)
                    {
                        await _fileService.UploadThumbnailAsync("albums", album.Id, smallThumbStream, targetSafeName, plainAlbumKey, small: true);
                    }
                }

                var resolvedContentType = FileHelper.GetContentType(att.FileName, att.ContentType);
                importedMedia.Add(new AlbumMedia
                {
                    FilePath = targetFilePath,
                    FileName = att.FileName,
                    ContentType = resolvedContentType,
                    FileSizeBytes = att.FileSizeBytes,
                    AddedByUserId = currentUserId,
                    AddedAt = DateTime.UtcNow,
                    HasServerThumbnail = hasThumb,
                    ImageWidth = att.ImageWidth,
                    ImageHeight = att.ImageHeight,
                    DurationSeconds = att.DurationSeconds
                });
                migratedSourcePaths.Add(normalizedPath);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to migrate chat attachment {FilePath} to album {AlbumId}", normalizedPath, album.Id);
            }
        }

        if (importedMedia.Count == 0)
        {
            if (createdNewAlbum)
            {
                _albums.Delete(album.Id);
                _albumLocks.TryRemove(album.Id, out _);
            }

            return SpokesResult<Album>.Failure("No valid media attachments could be imported into the album.", "FILE_NOT_FOUND");
        }

        var addResult = AddMedia(album.Id, currentUserId, importedMedia);
        if (!addResult.IsSuccess)
        {
            return SpokesResult<Album>.Failure(addResult.ErrorMessage ?? "Failed to add media to album.", addResult.Code ?? "SAVE_FAILED");
        }

        if (deleteSourceFiles)
        {
            var referencedElsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_chatMessages != null)
            {
                foreach (var msg in _chatMessages.GetByChannel(channelId))
                {
                    if (msg.IsDeleted || msg.Attachments == null)
                    {
                        continue;
                    }

                    bool isSameCallerMessage = !string.IsNullOrWhiteSpace(sourceMessageId) &&
                        string.Equals(msg.Id, sourceMessageId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(msg.SenderId, currentUserId, StringComparison.Ordinal);
                    if (isSameCallerMessage)
                    {
                        continue;
                    }

                    foreach (var att in msg.Attachments)
                    {
                        if (!string.IsNullOrWhiteSpace(att.FilePath))
                        {
                            referencedElsewhere.Add(att.FilePath.Split('?', '#')[0].Trim());
                        }
                    }
                }
            }

            foreach (var sourcePath in migratedSourcePaths)
            {
                var cleanSourcePath = sourcePath.Split('?', '#')[0].Trim();
                if (!cleanSourcePath.StartsWith(expectedChannelPrefix, StringComparison.OrdinalIgnoreCase) ||
                    cleanSourcePath.Contains("..", StringComparison.Ordinal) ||
                    referencedElsewhere.Contains(cleanSourcePath))
                {
                    continue;
                }

                try
                {
                    await _fileService.DeleteAsync(cleanSourcePath);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to delete migrated chat attachment {FilePath}", sourcePath);
                }
            }
        }

        album = _albums.GetById(album.Id) ?? album;
        return SpokesResult<Album>.Success(album);
    }
}
