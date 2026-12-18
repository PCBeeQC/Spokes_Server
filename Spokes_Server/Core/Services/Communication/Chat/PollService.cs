using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Communication.Chat;

public sealed class PollMentionSuggestion
{
    public required ChatPoll Poll { get; init; }
    public required string Question { get; init; }
    public required string OriginChannelId { get; init; }
    public required string OriginChannelName { get; init; }
    public bool IsFromCurrentChannel { get; init; }
    public int TotalVotes { get; init; }
}

public class PollService
{
    private readonly ChatPollRepository _polls;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly IChatAuthorizationService _chatAuth;
    private readonly ChatStateService _chatState;
    private readonly ICryptoService _crypto;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PollService>? _logger;
    private readonly IDataProtectionProvider? _dataProtectionProvider;
    private readonly CoreContext? _coreContext;
    private readonly ServerEscrowService? _escrowService;
    private readonly IUserPrivacyService? _privacyService;
    private readonly object _ballotSecretLock = new();
    private byte[]? _ballotSecret;
    private readonly ConcurrentDictionary<string, object> _pollLocks = new();

    private object GetPollLock(string pollId) => _pollLocks.GetOrAdd(pollId, _ => new object());

    public PollService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        IChatAuthorizationService? chatAuth = null,
        ChatStateService? chatState = null,
        ICryptoService? crypto = null,
        TimeProvider? timeProvider = null,
        ILogger<PollService>? logger = null,
        IDataProtectionProvider? dataProtectionProvider = null,
        CoreContext? coreContext = null,
        IChatProjectAccessProvider? projectAccess = null,
        ServerEscrowService? escrowService = null,
        IUserPrivacyService? privacyService = null)
    {
        ArgumentNullException.ThrowIfNull(communicationContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(communicationContext.ChatPolls);

        _polls = communicationContext.ChatPolls;
        _channels = communicationContext.ChatChannels;
        _employees = hrContext.Employees;
        _chatAuth = chatAuth ?? new ChatAuthorizationService(
            communicationContext,
            hrContext,
            privacyService: privacyService,
            projectAccess: projectAccess);
        _chatState = chatState ?? new ChatStateService();
        _crypto = crypto ?? new CryptoService();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _dataProtectionProvider = dataProtectionProvider;
        _coreContext = coreContext;
        _escrowService = escrowService;
        _privacyService = privacyService;
    }

    private byte[] GetOrCreateAnonymousBallotSecret()
    {
        var cached = Volatile.Read(ref _ballotSecret);
        if (cached != null)
        {
            return cached;
        }

        lock (_ballotSecretLock)
        {
            if (_ballotSecret != null)
            {
                return _ballotSecret;
            }

            const string protectorPurpose = "Spokes.AnonymousPollBallotKey.v1";
            if (_coreContext?.ServerConfigs != null && _dataProtectionProvider != null)
            {
                var protector = _dataProtectionProvider.CreateProtector(protectorPurpose);
                var config = _coreContext.ServerConfigs.GetOrCreateGlobalConfig();
                if (!string.IsNullOrWhiteSpace(config.AnonymousPollBallotSecretProtected))
                {
                    try
                    {
                        var unprotected = protector.Unprotect(config.AnonymousPollBallotSecretProtected);
                        var parsed = Convert.FromBase64String(unprotected);
                        if (parsed.Length == 32)
                        {
                            Volatile.Write(ref _ballotSecret, parsed);
                            return parsed;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Failed to unprotect AnonymousPollBallotSecretProtected; regenerating ballot HMAC key");
                    }
                }

                var generated = RandomNumberGenerator.GetBytes(32);
                config.AnonymousPollBallotSecretProtected = protector.Protect(Convert.ToBase64String(generated));
                _coreContext.ServerConfigs.Save(config);
                Volatile.Write(ref _ballotSecret, generated);
                return generated;
            }

            var fallback = RandomNumberGenerator.GetBytes(32);
            Volatile.Write(ref _ballotSecret, fallback);
            return fallback;
        }
    }

    private string ComputeAnonymousBallotToken(string pollId, string optionId, string userId)
    {
        var secret = GetOrCreateAnonymousBallotSecret();
        var payload = Encoding.UTF8.GetBytes($"spokes-poll-ballot:v1:{pollId}:{optionId}:{userId}");
        var mac = HMACSHA256.HashData(secret, payload);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    private static IEnumerable<string> GetPollChannelIds(ChatPoll poll)
    {
        if (!string.IsNullOrEmpty(poll.ChannelId))
        {
            yield return poll.ChannelId;
        }

        if (poll.SharedWithChannelIds is { Count: > 0 })
        {
            foreach (var sharedId in poll.SharedWithChannelIds)
            {
                if (!string.IsNullOrEmpty(sharedId) && !string.Equals(sharedId, poll.ChannelId, StringComparison.Ordinal))
                {
                    yield return sharedId;
                }
            }
        }
    }

    private bool HasUnencryptedChannel(ChatPoll poll)
    {
        foreach (var chId in GetPollChannelIds(poll))
        {
            var ch = _channels.GetById(chId);
            if (ch != null && !ch.IsEncrypted)
            {
                return true;
            }
        }
        return false;
    }

    private bool CanUserAccessPollInChannel(ChatPoll poll, Employee employee, string? viewingChannelId = null)
    {
        if (!string.IsNullOrEmpty(viewingChannelId))
        {
            if (!poll.IsInChannel(viewingChannelId))
            {
                return false;
            }

            var viewingChannel = _channels.GetById(viewingChannelId);
            return viewingChannel != null && _chatAuth.CanUserAccessChannel(viewingChannel, employee);
        }

        foreach (var chId in GetPollChannelIds(poll))
        {
            var ch = _channels.GetById(chId);
            if (ch != null && _chatAuth.CanUserAccessChannel(ch, employee))
            {
                return true;
            }
        }

        return false;
    }

    public HashSet<string> GetUserVotedOptionIds(string pollId, string requestingUserId, string? viewingChannelId = null)
    {
        var votedIds = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(requestingUserId))
        {
            return votedIds;
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return votedIds;
        }

        var employee = _employees.GetById(requestingUserId);
        if (employee == null || !CanUserAccessPollInChannel(poll, employee, viewingChannelId))
        {
            return votedIds;
        }

        foreach (var opt in poll.Options)
        {
            if (poll.IsAnonymous)
            {
                if (opt.AnonymousVoterTokens is { Count: > 0 } &&
                    opt.AnonymousVoterTokens.Contains(ComputeAnonymousBallotToken(poll.Id, opt.Id, requestingUserId)))
                {
                    votedIds.Add(opt.Id);
                }
            }
            else if (opt.VoterIds.Contains(requestingUserId))
            {
                votedIds.Add(opt.Id);
            }
        }

        return votedIds;
    }

    public ChatPoll? GetPollById(string pollId, string requestingUserId, string? expectedChannelId = null)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(requestingUserId))
        {
            return null;
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return null;
        }

        var employee = _employees.GetById(requestingUserId);
        if (employee == null || !CanUserAccessPollInChannel(poll, employee, expectedChannelId))
        {
            return null;
        }

        return ClonePoll(poll);
    }

    public List<ChatPoll> GetPollsForChannel(string channelId, string requestingUserId)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(requestingUserId))
        {
            return [];
        }

        var employee = _employees.GetById(requestingUserId);
        var channel = _channels.GetById(channelId);
        if (employee == null || channel == null || !_chatAuth.CanUserAccessChannel(channel, employee))
        {
            return [];
        }

        return _polls.GetAll()
            .Where(p => p.IsInChannel(channelId))
            .OrderByDescending(p => p.CreatedAt)
            .Select(ClonePoll)
            .ToList();
    }

    public List<PollMentionSuggestion> GetActiveMentionablePollsForUser(
        string currentChannelId,
        string requestingUserId,
        string? currentChannelKey = null,
        string? userPrivateKey = null)
    {
        if (string.IsNullOrWhiteSpace(currentChannelId) || string.IsNullOrWhiteSpace(requestingUserId))
        {
            return [];
        }

        var user = _employees.GetById(requestingUserId);
        var currentChannel = _channels.GetById(currentChannelId);
        if (user == null || !user.IsActive || user.IsSuspended || user.IsBanned ||
            currentChannel == null || !_chatAuth.CanUserAccessChannel(currentChannel, user))
        {
            return [];
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var results = new List<PollMentionSuggestion>();

        foreach (var poll in _polls.GetAll())
        {
            if (poll.IsExpired(now))
            {
                continue;
            }

            bool isInCurrentChannel = poll.IsInChannel(currentChannelId);
            if (!isInCurrentChannel)
            {
                if (!CanUserCrossPostPoll(poll, user))
                {
                    continue;
                }

                if (_privacyService != null &&
                    !_privacyService.CanShareContentToChannel(GetPollChannelIds(poll), currentChannelId))
                {
                    continue;
                }
            }

            if (isInCurrentChannel && !CanUserAccessPollInChannel(poll, user, currentChannelId))
            {
                continue;
            }

            var originChannel = _channels.GetById(poll.ChannelId);
            if (originChannel == null)
            {
                continue;
            }

            string? resolvedKey = null;
            if (poll.IsEncrypted)
            {
                resolvedKey = ResolvePlainPollKey(
                    poll,
                    isInCurrentChannel ? currentChannelId : poll.ChannelId,
                    isInCurrentChannel ? currentChannelKey : null,
                    requestingUserId,
                    userPrivateKey);

                if (string.IsNullOrEmpty(resolvedKey))
                {
                    // Skip locked encrypted polls whose DEK cannot currently be decrypted (prevents leaking ciphertext in suggestions)
                    continue;
                }
            }

            var displayPoll = DecryptPollWithResolvedKey(poll, resolvedKey);
            var originDisplayName = ResolveChannelLabel(originChannel, requestingUserId);

            results.Add(new PollMentionSuggestion
            {
                Poll = ClonePoll(poll),
                Question = displayPoll.Question,
                OriginChannelId = poll.ChannelId,
                OriginChannelName = originDisplayName,
                IsFromCurrentChannel = isInCurrentChannel,
                TotalVotes = poll.TotalVotes
            });
        }

        return results
            .OrderByDescending(r => r.IsFromCurrentChannel)
            .ThenByDescending(r => r.Poll.CreatedAt)
            .ToList();
    }

    private string ResolveChannelLabel(ChatChannel channel, string requestingUserId)
    {
        if (channel.ChannelType == ChatChannelType.Direct && channel.ParticipantIds is { Count: > 0 })
        {
            var otherId = channel.ParticipantIds.FirstOrDefault(id => !string.Equals(id, requestingUserId, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(otherId))
            {
                var other = _employees.GetById(otherId);
                if (other != null && !string.IsNullOrWhiteSpace(other.FullName))
                {
                    return other.FullName;
                }
            }
        }

        return !string.IsNullOrWhiteSpace(channel.Name) ? channel.Name : channel.Id;
    }

    public bool CanUserCrossPostPoll(ChatPoll? poll, Employee? user)
    {
        if (poll == null || user == null || !user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return false;
        }

        var originChannel = _channels.GetById(poll.ChannelId);
        if (originChannel == null || originChannel.IsArchived || !_chatAuth.CanUserAccessChannel(originChannel, user))
        {
            return false;
        }

        if (poll.CreatorId == user.Id)
        {
            return true;
        }

        // Preserve DM and private Group chat privacy — admins/moderators cannot cross-post someone else's private DM/Group poll.
        if (originChannel.ChannelType == ChatChannelType.Direct || originChannel.ChannelType == ChatChannelType.Group)
        {
            return false;
        }

        return _chatAuth.CanUserModerateChannel(originChannel, user);
    }

    public bool CanUserModifyPoll(ChatPoll? poll, Employee? user)
    {
        if (poll == null || user == null || !user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return false;
        }

        var channel = _channels.GetById(poll.ChannelId);
        if (channel == null || channel.IsArchived || !_chatAuth.CanUserAccessChannel(channel, user))
        {
            return false;
        }

        if (poll.CreatorId == user.Id)
        {
            return true;
        }

        if (channel.ChannelType == ChatChannelType.Direct || channel.ChannelType == ChatChannelType.Group)
        {
            return false;
        }

        if (user.IsAdmin)
        {
            return true;
        }

        if (!_chatAuth.CanUserModerateChannel(channel, user))
        {
            return false;
        }

        return _chatAuth.CanUserModerateChannelAuthor(user, poll.CreatorId, channel);
    }

    public bool CanUserEditPoll(ChatPoll? poll, Employee? user, string? viewingChannelId = null)
    {
        if (!CanUserModifyPoll(poll, user))
        {
            return false;
        }

        var channelId = !string.IsNullOrEmpty(viewingChannelId) && poll!.IsInChannel(viewingChannelId)
            ? viewingChannelId
            : poll!.ChannelId;
        var channel = _channels.GetById(channelId) ?? _channels.GetById(poll!.ChannelId);
        if (channel == null || !_chatAuth.CanUserPostToChannel(channel, user))
        {
            return false;
        }

        return poll.CreatorId == user!.Id || user.IsAdmin;
    }

    private static bool TryValidateEncryptedPollKey(
        ChatChannel channel,
        Employee actor,
        string? plainChannelKey,
        out string errorMessage,
        out string errorCode)
    {
        if (string.IsNullOrEmpty(plainChannelKey))
        {
            errorMessage = "Vault is locked. Channel key is required for encrypted polls.";
            errorCode = "VAULT_LOCKED";
            return false;
        }

        bool hasKeyAccess = channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, actor.Id, out _) ||
                            (!actor.HasVaultPassword && channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, "ServerMaster", out _));

        if (!hasKeyAccess)
        {
            errorMessage = "User does not hold an encryption key for this channel.";
            errorCode = "KEY_NOT_FOUND";
            return false;
        }

        errorMessage = string.Empty;
        errorCode = string.Empty;
        return true;
    }

    private bool TryDecryptChannelCurrentKeyForUser(
        ChatChannel channel,
        Employee actor,
        string? userPrivateKey,
        out string? plainChannelKey)
    {
        plainChannelKey = null;
        if (!channel.IsEncrypted)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(userPrivateKey) &&
            channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, actor.Id, out var cipherUserKey))
        {
            try
            {
                plainChannelKey = _crypto.DecryptRsa(cipherUserKey, userPrivateKey);
                return !string.IsNullOrEmpty(plainChannelKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to decrypt current epoch channel key for user {UserId} in channel {ChannelId}", actor.Id, channel.Id);
            }
        }

        if (!actor.HasVaultPassword &&
            _escrowService?.IsEscrowAvailable == true &&
            !string.IsNullOrEmpty(_escrowService.DecryptedEscrowPrivateKey) &&
            channel.TryGetEncryptedKeyForEpoch(channel.CurrentKeyEpoch, "ServerMaster", out var serverMasterCipherKey))
        {
            try
            {
                plainChannelKey = _crypto.DecryptRsa(serverMasterCipherKey, _escrowService.DecryptedEscrowPrivateKey);
                return !string.IsNullOrEmpty(plainChannelKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to decrypt ServerMaster channel key for channel {ChannelId}", channel.Id);
            }
        }

        return false;
    }

    private bool TryUnwrapPollKeyViaChannel(
        ChatChannel channel,
        Employee actor,
        string? userPrivateKey,
        string wrappedPollKey,
        out string? plainPollKey)
    {
        plainPollKey = null;
        if (!channel.IsEncrypted || string.IsNullOrEmpty(wrappedPollKey))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(userPrivateKey))
        {
            foreach (var cipherChannelKey in channel.GetAllEncryptedKeysForOwner(actor.Id))
            {
                try
                {
                    var channelKey = _crypto.DecryptRsa(cipherChannelKey, userPrivateKey);
                    plainPollKey = _crypto.DecryptAes(wrappedPollKey, channelKey);
                    if (!string.IsNullOrEmpty(plainPollKey))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Failed to unwrap poll key via user key in channel {ChannelId}", channel.Id);
                }
            }
        }
        else if (!actor.HasVaultPassword &&
                 _escrowService?.IsEscrowAvailable == true &&
                 !string.IsNullOrEmpty(_escrowService.DecryptedEscrowPrivateKey))
        {
            foreach (var serverMasterKey in channel.GetAllEncryptedKeysForOwner("ServerMaster"))
            {
                try
                {
                    var channelKey = _crypto.DecryptRsa(serverMasterKey, _escrowService.DecryptedEscrowPrivateKey);
                    plainPollKey = _crypto.DecryptAes(wrappedPollKey, channelKey);
                    if (!string.IsNullOrEmpty(plainPollKey))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Failed to unwrap poll key via ServerMaster in channel {ChannelId}", channel.Id);
                }
            }
        }

        return false;
    }

    internal string? ResolvePlainPollKey(
        ChatPoll poll,
        string? viewingChannelId,
        string? viewingChannelKey,
        string? requestingUserId,
        string? userPrivateKey)
    {
        if (!poll.IsEncrypted)
        {
            return null;
        }

        bool hasWrappedKeys = poll.EncryptedPollKeys is { Count: > 0 };
        if (!hasWrappedKeys)
        {
            // Legacy poll encrypted directly with origin channel AES key
            if (!string.IsNullOrEmpty(viewingChannelKey) &&
                (string.IsNullOrEmpty(viewingChannelId) || string.Equals(viewingChannelId, poll.ChannelId, StringComparison.Ordinal)))
            {
                return viewingChannelKey;
            }

            if (!string.IsNullOrEmpty(requestingUserId))
            {
                var emp = _employees.GetById(requestingUserId);
                var origin = _channels.GetById(poll.ChannelId);
                if (emp != null && origin != null && _chatAuth.CanUserAccessChannel(origin, emp))
                {
                    if (TryDecryptChannelCurrentKeyForUser(origin, emp, userPrivateKey, out var originKey))
                    {
                        return originKey;
                    }
                }
            }

            return null;
        }

        // 1. Direct unwrap using already-decrypted viewingChannelKey (fast path)
        var fastChannelId = !string.IsNullOrEmpty(viewingChannelId) ? viewingChannelId : poll.ChannelId;
        if (!string.IsNullOrEmpty(viewingChannelKey) &&
            !string.IsNullOrEmpty(fastChannelId) &&
            poll.EncryptedPollKeys!.TryGetValue($"Channel_{fastChannelId}", out var wrappedForChannel))
        {
            try
            {
                return _crypto.DecryptAes(wrappedForChannel, viewingChannelKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to unwrap poll DEK with viewing channel key for poll {PollId} in channel {ChannelId}", poll.Id, fastChannelId);
            }
        }

        // 2. Direct user RSA key (creator)
        if (!string.IsNullOrEmpty(requestingUserId) &&
            !string.IsNullOrEmpty(userPrivateKey) &&
            poll.EncryptedPollKeys!.TryGetValue(requestingUserId, out var wrappedForUser))
        {
            try
            {
                return _crypto.DecryptRsa(wrappedForUser, userPrivateKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to unwrap poll DEK directly for user {UserId} on poll {PollId}", requestingUserId, poll.Id);
            }
        }

        // 3. Channel keys across origin + shared channels accessible to requestingUserId
        if (!string.IsNullOrEmpty(requestingUserId))
        {
            var emp = _employees.GetById(requestingUserId);
            if (emp != null)
            {
                foreach (var chId in GetPollChannelIds(poll))
                {
                    if (poll.EncryptedPollKeys!.TryGetValue($"Channel_{chId}", out var wrappedChKey))
                    {
                        var ch = _channels.GetById(chId);
                        if (ch != null && _chatAuth.CanUserAccessChannel(ch, emp) &&
                            TryUnwrapPollKeyViaChannel(ch, emp, userPrivateKey, wrappedChKey, out var unwrapped))
                        {
                            return unwrapped;
                        }
                    }
                }
            }
        }

        // 4. Server Escrow fallback when poll is shared with an unencrypted channel
        if (HasUnencryptedChannel(poll) &&
            _escrowService?.IsEscrowAvailable == true &&
            !string.IsNullOrEmpty(_escrowService.DecryptedEscrowPrivateKey) &&
            poll.EncryptedPollKeys!.TryGetValue("Escrow", out var wrappedEscrow))
        {
            try
            {
                return _crypto.DecryptRsa(wrappedEscrow, _escrowService.DecryptedEscrowPrivateKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to unwrap poll DEK via server escrow for poll {PollId}", poll.Id);
            }
        }

        return null;
    }

    private ChatPoll DecryptPollWithResolvedKey(ChatPoll poll, string? plainPollKey)
    {
        var copy = ClonePoll(poll);
        if (!copy.IsEncrypted || string.IsNullOrEmpty(plainPollKey))
        {
            return copy;
        }

        try
        {
            copy.Question = _crypto.DecryptAes(copy.Question, plainPollKey);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to decrypt poll question for poll {PollId}", copy.Id);
        }

        foreach (var opt in copy.Options)
        {
            try
            {
                opt.Text = _crypto.DecryptAes(opt.Text, plainPollKey);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to decrypt poll option {OptionId} for poll {PollId}", opt.Id, copy.Id);
            }
        }

        return copy;
    }

    public ChatPoll DecryptPollForDisplay(ChatPoll poll, string? plainChannelKey)
    {
        ArgumentNullException.ThrowIfNull(poll);
        var resolvedKey = ResolvePlainPollKey(poll, viewingChannelId: null, viewingChannelKey: plainChannelKey, requestingUserId: null, userPrivateKey: null);
        return DecryptPollWithResolvedKey(poll, resolvedKey);
    }

    public ChatPoll DecryptPollForDisplay(
        ChatPoll poll,
        string? viewingChannelId,
        string? viewingChannelKey,
        string? requestingUserId,
        string? userPrivateKey = null)
    {
        ArgumentNullException.ThrowIfNull(poll);
        var resolvedKey = ResolvePlainPollKey(poll, viewingChannelId, viewingChannelKey, requestingUserId, userPrivateKey);
        return DecryptPollWithResolvedKey(poll, resolvedKey);
    }

    public SpokesResult<ChatPoll> CreatePoll(ChatPoll poll, string creatorId, string? plainChannelKey = null)
    {
        if (poll == null)
        {
            return SpokesResult<ChatPoll>.Failure("Poll cannot be null.", "INVALID_ARGUMENT");
        }

        if (string.IsNullOrWhiteSpace(creatorId))
        {
            return SpokesResult<ChatPoll>.Failure("Creator ID is required.", "INVALID_ARGUMENT");
        }

        var creator = _employees.GetById(creatorId);
        if (creator == null)
        {
            return SpokesResult<ChatPoll>.Failure($"User '{creatorId}' not found.", "NOT_FOUND");
        }

        if (!creator.IsActive || creator.IsSuspended || creator.IsBanned)
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to post a poll.", "FORBIDDEN");
        }

        var channel = _channels.GetById(poll.ChannelId);
        if (channel == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Channel '{poll.ChannelId}' not found.", "NOT_FOUND");
        }

        if (!_chatAuth.CanUserAccessChannel(channel, creator) || !_chatAuth.CanUserPostToChannel(channel, creator))
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to post a poll in this channel.", "FORBIDDEN");
        }

        if (channel.IsEncrypted && !TryValidateEncryptedPollKey(channel, creator, plainChannelKey, out var encError, out var encCode))
        {
            return SpokesResult<ChatPoll>.Failure(encError, encCode);
        }

        var cleanQuestion = poll.Question?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanQuestion))
        {
            return SpokesResult<ChatPoll>.Failure("Poll question is required.", "INVALID_ARGUMENT");
        }

        var validOptions = (poll.Options ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o.Text))
            .Select(o => new ChatPollOption
            {
                Id = string.IsNullOrWhiteSpace(o.Id) ? Guid.NewGuid().ToString() : o.Id,
                Text = o.Text.Trim(),
                Emoji = string.IsNullOrWhiteSpace(o.Emoji) ? null : o.Emoji.Trim(),
                AddedByUserId = poll.IsAnonymous ? null : creatorId,
                AnonymousVoteCount = 0,
                VoterIds = [],
                AnonymousVoterTokens = []
            })
            .ToList();

        if (validOptions.Count < 2)
        {
            return SpokesResult<ChatPoll>.Failure("A poll must have at least 2 options.", "INVALID_ARGUMENT");
        }

        poll.Id = string.IsNullOrWhiteSpace(poll.Id) ? Guid.NewGuid().ToString() : poll.Id;
        poll.CreatorId = creatorId;
        poll.CreatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        poll.Question = cleanQuestion;
        poll.Options = validOptions;
        poll.SharedWithChannelIds = [];
        poll.EncryptedPollKeys = [];
        poll.IsEncrypted = false;

        if (channel.IsEncrypted)
        {
            try
            {
                var pollDek = _crypto.GenerateAesKeyBase64();
                poll.Question = _crypto.EncryptAes(poll.Question, pollDek);
                foreach (var opt in poll.Options)
                {
                    opt.Text = _crypto.EncryptAes(opt.Text, pollDek);
                }

                poll.EncryptedPollKeys[$"Channel_{channel.Id}"] = _crypto.EncryptAes(pollDek, plainChannelKey!);
                if (!string.IsNullOrWhiteSpace(creator.PublicKey))
                {
                    try
                    {
                        poll.EncryptedPollKeys[creatorId] = _crypto.EncryptRsa(pollDek, creator.PublicKey);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(ex, "Failed to wrap poll DEK for creator {CreatorId} on poll {PollId}", creatorId, poll.Id);
                    }
                }

                poll.IsEncrypted = true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to encrypt poll {PollId} for channel {ChannelId}", poll.Id, channel.Id);
                return SpokesResult<ChatPoll>.Failure($"Failed to encrypt poll: {ex.Message}", "CRYPTO_FAILED");
            }
        }

        _polls.Save(poll);
        BroadcastPollUpdated(poll);

        return SpokesResult<ChatPoll>.Success(ClonePoll(poll));
    }

    public SpokesResult<ChatPoll> UpdatePoll(
        ChatPoll updatedPoll,
        string userId,
        string? plainChannelKey = null,
        string? viewingChannelId = null,
        string? userPrivateKey = null)
    {
        if (updatedPoll == null || string.IsNullOrWhiteSpace(updatedPoll.Id))
        {
            return SpokesResult<ChatPoll>.Failure("Valid poll is required.", "INVALID_ARGUMENT");
        }

        var user = _employees.GetById(userId);
        if (user == null)
        {
            return SpokesResult<ChatPoll>.Failure($"User '{userId}' not found.", "NOT_FOUND");
        }

        if (!user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to edit this poll.", "FORBIDDEN");
        }

        var existing = _polls.GetById(updatedPoll.Id);
        if (existing == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Poll '{updatedPoll.Id}' not found.", "NOT_FOUND");
        }

        var channel = _channels.GetById(existing.ChannelId);
        if (channel == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Channel '{existing.ChannelId}' not found.", "NOT_FOUND");
        }

        var effectiveChannelId = !string.IsNullOrEmpty(viewingChannelId) && existing.IsInChannel(viewingChannelId)
            ? viewingChannelId
            : existing.ChannelId;
        var effectiveChannel = _channels.GetById(effectiveChannelId) ?? channel;

        if (!CanUserEditPoll(existing, user, effectiveChannelId))
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to edit this poll.", "FORBIDDEN");
        }

        bool requiresEncryption = existing.IsEncrypted || (channel.IsEncrypted && existing.SharedWithChannelIds.Count == 0);
        string? encryptionKey = null;
        if (requiresEncryption)
        {
            if (effectiveChannel.IsEncrypted && string.IsNullOrEmpty(userPrivateKey) &&
                !TryValidateEncryptedPollKey(effectiveChannel, user, plainChannelKey, out var effectiveEncErr, out var effectiveEncCode))
            {
                return SpokesResult<ChatPoll>.Failure(effectiveEncErr, effectiveEncCode);
            }

            if (existing.IsEncrypted && existing.EncryptedPollKeys is { Count: > 0 })
            {
                encryptionKey = ResolvePlainPollKey(existing, effectiveChannelId, plainChannelKey, userId, userPrivateKey);
                if (string.IsNullOrEmpty(encryptionKey))
                {
                    return SpokesResult<ChatPoll>.Failure("Vault is locked. Encryption key is required to edit this poll.", "VAULT_LOCKED");
                }
            }
            else
            {
                if (!TryValidateEncryptedPollKey(channel, user, plainChannelKey, out var updEncError, out var updEncCode))
                {
                    return SpokesResult<ChatPoll>.Failure(updEncError, updEncCode);
                }
                encryptionKey = plainChannelKey;
            }
        }

        var cleanQuestion = updatedPoll.Question?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanQuestion))
        {
            return SpokesResult<ChatPoll>.Failure("Poll question is required.", "INVALID_ARGUMENT");
        }

        var incomingOptions = (updatedPoll.Options ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o.Text))
            .ToList();

        if (incomingOptions.Count < 2)
        {
            return SpokesResult<ChatPoll>.Failure("A poll must have at least 2 options.", "INVALID_ARGUMENT");
        }

        lock (GetPollLock(existing.Id))
        {
            existing = _polls.GetById(existing.Id) ?? existing;

            if (existing.IsAnonymous && !updatedPoll.IsAnonymous)
            {
                return SpokesResult<ChatPoll>.Failure("Anonymous voting cannot be disabled once enabled.", "INVALID_OPERATION");
            }

            var isAnonymous = existing.IsAnonymous || updatedPoll.IsAnonymous;
            var existingOptionsById = existing.Options.ToDictionary(o => o.Id, o => o);
            var mergedOptions = new List<ChatPollOption>();

            try
            {
                // If upgrading a previously unencrypted poll in an encrypted channel, create a DEK
                if (requiresEncryption && !existing.IsEncrypted && existing.EncryptedPollKeys.Count == 0 && !string.IsNullOrEmpty(plainChannelKey))
                {
                    var newDek = _crypto.GenerateAesKeyBase64();
                    existing.EncryptedPollKeys[$"Channel_{channel.Id}"] = _crypto.EncryptAes(newDek, plainChannelKey);
                    if (!string.IsNullOrWhiteSpace(user.PublicKey))
                    {
                        try
                        {
                            existing.EncryptedPollKeys[existing.CreatorId] = _crypto.EncryptRsa(newDek, user.PublicKey);
                        }
                        catch { }
                    }
                    encryptionKey = newDek;
                }

                foreach (var incoming in incomingOptions)
                {
                    var optId = string.IsNullOrWhiteSpace(incoming.Id) ? Guid.NewGuid().ToString() : incoming.Id;
                    existingOptionsById.TryGetValue(optId, out var previousOpt);

                    var optText = incoming.Text.Trim();
                    if (requiresEncryption)
                    {
                        optText = _crypto.EncryptAes(optText, encryptionKey!);
                    }

                    if (isAnonymous)
                    {
                        var prevTokens = previousOpt?.AnonymousVoterTokens?
                            .Where(t => !string.IsNullOrWhiteSpace(t))
                            .Distinct(StringComparer.Ordinal)
                            .ToList() ?? [];
                        if (prevTokens.Count == 0 && !existing.IsAnonymous && previousOpt?.VoterIds is { Count: > 0 })
                        {
                            prevTokens = previousOpt.VoterIds
                                .Where(v => !string.IsNullOrWhiteSpace(v))
                                .Select(v => ComputeAnonymousBallotToken(existing.Id, optId, v))
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                        }

                        mergedOptions.Add(new ChatPollOption
                        {
                            Id = optId,
                            Text = optText,
                            Emoji = string.IsNullOrWhiteSpace(incoming.Emoji) ? null : incoming.Emoji.Trim(),
                            AddedByUserId = null,
                            AnonymousVoterTokens = prevTokens,
                            AnonymousVoteCount = previousOpt != null
                                ? Math.Max(0, Math.Max(previousOpt.VoteCount, prevTokens.Count))
                                : 0,
                            VoterIds = []
                        });
                    }
                    else
                    {
                        mergedOptions.Add(new ChatPollOption
                        {
                            Id = optId,
                            Text = optText,
                            Emoji = string.IsNullOrWhiteSpace(incoming.Emoji) ? null : incoming.Emoji.Trim(),
                            AddedByUserId = previousOpt != null
                                ? (string.IsNullOrWhiteSpace(previousOpt.AddedByUserId) ? existing.CreatorId : previousOpt.AddedByUserId)
                                : userId,
                            AnonymousVoteCount = 0,
                            AnonymousVoterTokens = [],
                            VoterIds = previousOpt != null
                                ? previousOpt.VoterIds.Distinct().ToList()
                                : []
                        });
                    }
                }

                // If switching from multi-choice to single-choice on a non-anonymous poll, keep only the first voted option per user
                if (!isAnonymous && !updatedPoll.AllowMultipleAnswers)
                {
                    var seenVoters = new HashSet<string>();
                    foreach (var opt in mergedOptions)
                    {
                        opt.VoterIds.RemoveAll(voterId => !seenVoters.Add(voterId));
                    }
                }

                if (requiresEncryption)
                {
                    existing.Question = _crypto.EncryptAes(cleanQuestion, encryptionKey!);
                    existing.IsEncrypted = true;
                }
                else
                {
                    existing.Question = cleanQuestion;
                    existing.IsEncrypted = false;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to encrypt updated poll {PollId} for channel {ChannelId}", existing.Id, channel.Id);
                return SpokesResult<ChatPoll>.Failure($"Failed to encrypt poll: {ex.Message}", "CRYPTO_FAILED");
            }

            existing.Options = mergedOptions;
            existing.AllowMultipleAnswers = updatedPoll.AllowMultipleAnswers;
            existing.AllowAddOptions = updatedPoll.AllowAddOptions;
            existing.IsAnonymous = isAnonymous;
            existing.ExpiresAt = updatedPoll.ExpiresAt;
            existing.IsClosed = updatedPoll.IsClosed;

            _polls.Save(existing);
            BroadcastPollUpdated(existing);
            return SpokesResult<ChatPoll>.Success(ClonePoll(existing));
        }
    }

    public SpokesResult<ChatPoll> ToggleVote(string pollId, string optionId, string userId, string? viewingChannelId = null)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(optionId) || string.IsNullOrWhiteSpace(userId))
        {
            return SpokesResult<ChatPoll>.Failure("Poll ID, option ID, and user ID are required.", "INVALID_ARGUMENT");
        }

        var user = _employees.GetById(userId);
        if (user == null)
        {
            return SpokesResult<ChatPoll>.Failure($"User '{userId}' not found.", "NOT_FOUND");
        }

        if (!user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to vote.", "FORBIDDEN");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        var originChannel = _channels.GetById(poll.ChannelId);
        if (originChannel == null || originChannel.IsArchived)
        {
            return SpokesResult<ChatPoll>.Failure("Cannot vote on a poll in an archived channel.", "CHANNEL_ARCHIVED");
        }

        if (!string.IsNullOrEmpty(viewingChannelId))
        {
            var viewingChannel = _channels.GetById(viewingChannelId);
            if (viewingChannel == null || viewingChannel.IsArchived)
            {
                return SpokesResult<ChatPoll>.Failure("Cannot vote on a poll in an archived channel.", "CHANNEL_ARCHIVED");
            }
        }

        if (!CanUserAccessPollInChannel(poll, user, viewingChannelId))
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to vote in this channel.", "FORBIDDEN");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        lock (GetPollLock(pollId))
        {
            poll = _polls.GetById(pollId) ?? poll;
            if (poll.IsExpired(now))
            {
                return SpokesResult<ChatPoll>.Failure("This poll has ended.", "POLL_CLOSED");
            }

            var targetOption = poll.Options.FirstOrDefault(o => o.Id == optionId);
            if (targetOption == null)
            {
                return SpokesResult<ChatPoll>.Failure($"Option '{optionId}' not found.", "NOT_FOUND");
            }

            if (poll.IsAnonymous)
            {
                // Anonymous polls never record plaintext voter IDs in RAM or on disk.
                // Option-scoped keyed HMAC tokens prevent duplicate votes / ballot stuffing
                // without storing plaintext user IDs or cross-option correlation.
                NormalizeAnonymousPollOptions(poll);

                var targetToken = ComputeAnonymousBallotToken(poll.Id, targetOption.Id, userId);
                if (targetOption.AnonymousVoterTokens.Remove(targetToken))
                {
                    targetOption.AnonymousVoteCount = Math.Max(0, Math.Max(targetOption.AnonymousVoteCount - 1, targetOption.AnonymousVoterTokens.Count));
                }
                else
                {
                    ClearSingleChoiceVotesForUser(poll, userId, excludeOptionId: targetOption.Id);
                    targetOption.AnonymousVoterTokens.Add(targetToken);
                    targetOption.AnonymousVoteCount = Math.Max(targetOption.AnonymousVoteCount + 1, targetOption.AnonymousVoterTokens.Count);
                }
            }
            else if (targetOption.VoterIds.Contains(userId))
            {
                targetOption.VoterIds.Remove(userId);
            }
            else
            {
                ClearSingleChoiceVotesForUser(poll, userId);
                targetOption.VoterIds.Add(userId);
            }

            _polls.Save(poll);
            BroadcastPollUpdated(poll);
            return SpokesResult<ChatPoll>.Success(ClonePoll(poll));
        }
    }

    public SpokesResult<ChatPoll> AddParticipantOption(
        string pollId,
        string userId,
        string optionText,
        string? emoji = null,
        string? plainChannelKey = null,
        string? viewingChannelId = null,
        string? userPrivateKey = null)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(userId))
        {
            return SpokesResult<ChatPoll>.Failure("Poll ID and user ID are required.", "INVALID_ARGUMENT");
        }

        var cleanText = optionText?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanText))
        {
            return SpokesResult<ChatPoll>.Failure("Option text cannot be empty.", "INVALID_ARGUMENT");
        }

        var user = _employees.GetById(userId);
        if (user == null)
        {
            return SpokesResult<ChatPoll>.Failure($"User '{userId}' not found.", "NOT_FOUND");
        }

        if (!user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to add options.", "FORBIDDEN");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        var targetChannelId = !string.IsNullOrEmpty(viewingChannelId) ? viewingChannelId : poll.ChannelId;
        var channel = poll.IsInChannel(targetChannelId) ? _channels.GetById(targetChannelId) : null;
        if (channel == null || !_chatAuth.CanUserAccessChannel(channel, user) || !_chatAuth.CanUserPostToChannel(channel, user))
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to add options in this channel.", "FORBIDDEN");
        }

        var originChannel = _channels.GetById(poll.ChannelId);
        if (originChannel == null || originChannel.IsArchived || channel.IsArchived)
        {
            return SpokesResult<ChatPoll>.Failure("Cannot add options to a poll in an archived channel.", "CHANNEL_ARCHIVED");
        }
        bool requiresEncryption = poll.IsEncrypted || (originChannel.IsEncrypted && poll.SharedWithChannelIds.Count == 0);
        string? encryptionKey = null;
        if (requiresEncryption)
        {
            if (channel.IsEncrypted && string.IsNullOrEmpty(userPrivateKey) &&
                !TryValidateEncryptedPollKey(channel, user, plainChannelKey, out var targetEncErr, out var targetEncCode))
            {
                return SpokesResult<ChatPoll>.Failure(targetEncErr, targetEncCode);
            }

            if (poll.IsEncrypted && poll.EncryptedPollKeys is { Count: > 0 })
            {
                encryptionKey = ResolvePlainPollKey(poll, targetChannelId, plainChannelKey, userId, userPrivateKey);
                if (string.IsNullOrEmpty(encryptionKey))
                {
                    return SpokesResult<ChatPoll>.Failure("Vault is locked. Channel key is required for encrypted polls.", "VAULT_LOCKED");
                }
            }
            else
            {
                if (!TryValidateEncryptedPollKey(channel, user, plainChannelKey, out var optEncError, out var optEncCode))
                {
                    return SpokesResult<ChatPoll>.Failure(optEncError, optEncCode);
                }
                encryptionKey = plainChannelKey;
            }
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        lock (GetPollLock(pollId))
        {
            poll = _polls.GetById(pollId) ?? poll;
            if (poll.IsExpired(now))
            {
                return SpokesResult<ChatPoll>.Failure("This poll has ended.", "POLL_CLOSED");
            }

            if (!poll.AllowAddOptions && !CanUserModifyPoll(poll, user))
            {
                return SpokesResult<ChatPoll>.Failure("Adding options is disabled for this poll.", "FORBIDDEN");
            }

            if (poll.Options.Count >= 20)
            {
                return SpokesResult<ChatPoll>.Failure("Maximum number of poll options reached.", "LIMIT_EXCEEDED");
            }

            var storedText = cleanText;
            if (requiresEncryption)
            {
                try
                {
                    storedText = _crypto.EncryptAes(cleanText, encryptionKey!);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to encrypt participant poll option for poll {PollId}", pollId);
                    return SpokesResult<ChatPoll>.Failure($"Failed to encrypt poll option: {ex.Message}", "CRYPTO_FAILED");
                }
            }

            var newOptionId = Guid.NewGuid().ToString();
            if (poll.IsAnonymous)
            {
                NormalizeAnonymousPollOptions(poll);
            }
            ClearSingleChoiceVotesForUser(poll, userId);

            var newOption = new ChatPollOption
            {
                Id = newOptionId,
                Text = storedText,
                Emoji = string.IsNullOrWhiteSpace(emoji) ? null : emoji.Trim(),
                AddedByUserId = poll.IsAnonymous ? null : userId,
                AnonymousVoteCount = poll.IsAnonymous ? 1 : 0,
                VoterIds = poll.IsAnonymous ? [] : [userId],
                AnonymousVoterTokens = poll.IsAnonymous
                    ? [ComputeAnonymousBallotToken(poll.Id, newOptionId, userId)]
                    : []
            };

            poll.Options.Add(newOption);
            _polls.Save(poll);
            BroadcastPollUpdated(poll);
            return SpokesResult<ChatPoll>.Success(ClonePoll(poll));
        }
    }

    public SpokesResult<ChatPoll> SetPollClosed(string pollId, string userId, bool isClosed)
    {
        var user = _employees.GetById(userId);
        if (user == null)
        {
            return SpokesResult<ChatPoll>.Failure($"User '{userId}' not found.", "NOT_FOUND");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult<ChatPoll>.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        if (!CanUserModifyPoll(poll, user))
        {
            return SpokesResult<ChatPoll>.Failure("User is not authorized to close or reopen this poll.", "FORBIDDEN");
        }

        lock (GetPollLock(pollId))
        {
            poll = _polls.GetById(pollId) ?? poll;
            poll.IsClosed = isClosed;
            if (!isClosed && poll.ExpiresAt.HasValue && poll.ExpiresAt.Value <= _timeProvider.GetUtcNow().UtcDateTime)
            {
                poll.ExpiresAt = null;
            }
            _polls.Save(poll);
            BroadcastPollUpdated(poll);
            return SpokesResult<ChatPoll>.Success(ClonePoll(poll));
        }
    }

    public SpokesResult DeletePoll(string pollId, string userId)
    {
        var user = _employees.GetById(userId);
        if (user == null)
        {
            return SpokesResult.Failure($"User '{userId}' not found.", "NOT_FOUND");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        if (!CanUserModifyPoll(poll, user))
        {
            return SpokesResult.Failure("User is not authorized to delete this poll.", "FORBIDDEN");
        }

        _polls.Delete(pollId);
        _pollLocks.TryRemove(pollId, out _);
        _chatState.NotifyPollDeleted(pollId);

        return SpokesResult.Success();
    }

    public SpokesResult SharePollWithChannel(
        string pollId,
        string currentUserId,
        string targetChannelId,
        string? currentPrivateKey = null)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(currentUserId) || string.IsNullOrWhiteSpace(targetChannelId))
        {
            return SpokesResult.Failure("Poll ID, user ID, and target channel ID are required.", "INVALID_ARGUMENT");
        }

        var user = _employees.GetById(currentUserId);
        if (user == null || !user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return SpokesResult.Failure("User is not authorized to share polls.", "FORBIDDEN");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        var targetChannel = _channels.GetById(targetChannelId);
        if (targetChannel == null)
        {
            return SpokesResult.Failure($"Channel '{targetChannelId}' not found.", "NOT_FOUND");
        }

        var originChannelForArchiveCheck = _channels.GetById(poll.ChannelId);
        if (originChannelForArchiveCheck == null || originChannelForArchiveCheck.IsArchived || targetChannel.IsArchived)
        {
            return SpokesResult.Failure("Cannot cross-post a poll from or to an archived channel.", "CHANNEL_ARCHIVED");
        }

        lock (GetPollLock(pollId))
        {
            poll = _polls.GetById(pollId) ?? poll;

            if (poll.IsInChannel(targetChannelId))
            {
                if (!_chatAuth.CanUserAccessChannel(targetChannel, user) || !_chatAuth.CanUserPostToChannel(targetChannel, user))
                {
                    return SpokesResult.Failure($"User '{currentUserId}' is not authorized to post to channel '{targetChannelId}'.", "FORBIDDEN");
                }

                return SpokesResult.Success();
            }

            if (poll.IsExpired(_timeProvider.GetUtcNow().UtcDateTime))
            {
                return SpokesResult.Failure("Expired or closed polls cannot be cross-posted to another channel.", "POLL_CLOSED");
            }

            if (!CanUserCrossPostPoll(poll, user))
            {
                return SpokesResult.Failure("Only the poll creator, an administrator, or a moderator can cross-post this poll to another channel.", "FORBIDDEN");
            }

            if (!_chatAuth.CanUserAccessChannel(targetChannel, user) || !_chatAuth.CanUserPostToChannel(targetChannel, user))
            {
                return SpokesResult.Failure($"User '{currentUserId}' is not authorized to post to channel '{targetChannelId}'.", "FORBIDDEN");
            }

            if (_privacyService != null &&
                !_privacyService.CanShareContentToChannel(GetPollChannelIds(poll), targetChannelId))
            {
                return SpokesResult.Failure("Cross-silo sharing of polls is disabled in Silo Privacy settings.", "FORBIDDEN");
            }

            if (poll.IsEncrypted)
            {
                string? plainPollKey;
                if (poll.EncryptedPollKeys is not { Count: > 0 })
                {
                    // Legacy encrypted poll (encrypted directly with origin channel AES key):
                    // Migrate in-place to a dedicated per-poll DEK so the origin channel's message key is never wrapped for another channel.
                    var originChannel = _channels.GetById(poll.ChannelId);
                    if (originChannel == null || !TryDecryptChannelCurrentKeyForUser(originChannel, user, currentPrivateKey, out var originChannelKey) || string.IsNullOrEmpty(originChannelKey))
                    {
                        return SpokesResult.Failure("Cannot cross-post encrypted poll: unlock your vault to access the origin channel key.", "ENCRYPTION_ERROR");
                    }

                    try
                    {
                        var plainQuestion = _crypto.DecryptAes(poll.Question, originChannelKey);
                        var plainOptionTexts = poll.Options.Select(o => _crypto.DecryptAes(o.Text, originChannelKey)).ToList();

                        var newDek = _crypto.GenerateAesKeyBase64();
                        poll.Question = _crypto.EncryptAes(plainQuestion, newDek);
                        for (int i = 0; i < poll.Options.Count; i++)
                        {
                            poll.Options[i].Text = _crypto.EncryptAes(plainOptionTexts[i], newDek);
                        }

                        poll.EncryptedPollKeys = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [$"Channel_{poll.ChannelId}"] = _crypto.EncryptAes(newDek, originChannelKey)
                        };

                        var creator = _employees.GetById(poll.CreatorId);
                        if (creator != null && !string.IsNullOrWhiteSpace(creator.PublicKey))
                        {
                            try
                            {
                                poll.EncryptedPollKeys[poll.CreatorId] = _crypto.EncryptRsa(newDek, creator.PublicKey);
                            }
                            catch (Exception ex)
                            {
                                _logger?.LogDebug(ex, "Failed to wrap migrated poll DEK for creator {CreatorId} on poll {PollId}", poll.CreatorId, poll.Id);
                            }
                        }

                        plainPollKey = newDek;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Failed to migrate legacy encrypted poll {PollId} to per-poll DEK", poll.Id);
                        return SpokesResult.Failure($"Cannot cross-post encrypted poll: {ex.Message}", "ENCRYPTION_ERROR");
                    }
                }
                else
                {
                    plainPollKey = ResolvePlainPollKey(poll, viewingChannelId: null, viewingChannelKey: null, requestingUserId: currentUserId, userPrivateKey: currentPrivateKey);
                }

                if (string.IsNullOrEmpty(plainPollKey))
                {
                    return SpokesResult.Failure("Cannot cross-post encrypted poll: unlock your vault to access the poll key.", "ENCRYPTION_ERROR");
                }

                if (targetChannel.IsEncrypted)
                {
                    if (!TryDecryptChannelCurrentKeyForUser(targetChannel, user, currentPrivateKey, out var targetPlainChannelKey) || string.IsNullOrEmpty(targetPlainChannelKey))
                    {
                        return SpokesResult.Failure("Cannot cross-post encrypted poll: target channel encryption key is unavailable.", "ENCRYPTION_ERROR");
                    }

                    try
                    {
                        poll.EncryptedPollKeys[$"Channel_{targetChannelId}"] = _crypto.EncryptAes(plainPollKey, targetPlainChannelKey);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Failed to wrap poll DEK for encrypted target channel {ChannelId} on poll {PollId}", targetChannelId, poll.Id);
                        return SpokesResult.Failure($"Failed to wrap poll key for target channel: {ex.Message}", "ENCRYPTION_ERROR");
                    }
                }
                else
                {
                    if (_escrowService?.IsEscrowAvailable == true && !string.IsNullOrEmpty(_escrowService.EscrowPublicKey))
                    {
                        try
                        {
                            poll.EncryptedPollKeys["Escrow"] = _crypto.EncryptRsa(plainPollKey, _escrowService.EscrowPublicKey);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogError(ex, "Failed to wrap poll DEK with server escrow for unencrypted target channel {ChannelId} on poll {PollId}", targetChannelId, poll.Id);
                            return SpokesResult.Failure($"Failed to wrap poll key for target channel: {ex.Message}", "ENCRYPTION_ERROR");
                        }
                    }
                    else
                    {
                        return SpokesResult.Failure("Cannot cross-post an encrypted poll to an unencrypted channel while server escrow is unavailable.", "ENCRYPTION_ERROR");
                    }
                }
            }

            poll.SharedWithChannelIds ??= [];
            if (!poll.SharedWithChannelIds.Contains(targetChannelId, StringComparer.Ordinal))
            {
                poll.SharedWithChannelIds.Add(targetChannelId);
            }

            _polls.Save(poll);
            BroadcastPollUpdated(poll);
            return SpokesResult.Success();
        }
    }

    public SpokesResult UnsharePollWithChannel(string pollId, string currentUserId, string channelId)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(currentUserId) || string.IsNullOrWhiteSpace(channelId))
        {
            return SpokesResult.Failure("Poll ID, user ID, and channel ID are required.", "INVALID_ARGUMENT");
        }

        var user = _employees.GetById(currentUserId);
        if (user == null || !user.IsActive || user.IsSuspended || user.IsBanned)
        {
            return SpokesResult.Failure("User is not authorized to unshare polls.", "FORBIDDEN");
        }

        var poll = _polls.GetById(pollId);
        if (poll == null)
        {
            return SpokesResult.Failure($"Poll '{pollId}' not found.", "NOT_FOUND");
        }

        if (string.Equals(poll.ChannelId, channelId, StringComparison.Ordinal))
        {
            return SpokesResult.Success();
        }

        if (!CanUserCrossPostPoll(poll, user))
        {
            return SpokesResult.Failure("User is not authorized to unshare this poll.", "FORBIDDEN");
        }

        RemoveChannelShareCore(pollId, channelId);
        return SpokesResult.Success();
    }

    public void RemoveChannelShareForScrubbedMentions(string pollId, string channelId)
    {
        if (string.IsNullOrWhiteSpace(pollId) || string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        RemoveChannelShareCore(pollId, channelId);
    }

    public void RemoveDeletedChannelShares(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        var channelKeyName = $"Channel_{channelId}";
        var affectedPollIds = _polls.GetAll()
            .Where(p => !string.Equals(p.ChannelId, channelId, StringComparison.Ordinal) &&
                        ((p.SharedWithChannelIds != null && p.SharedWithChannelIds.Contains(channelId, StringComparer.Ordinal)) ||
                         (p.EncryptedPollKeys != null && p.EncryptedPollKeys.ContainsKey(channelKeyName))))
            .Select(p => p.Id)
            .ToList();

        foreach (var pollId in affectedPollIds)
        {
            RemoveChannelShareCore(pollId, channelId);
        }
    }

    private void RemoveChannelShareCore(string pollId, string channelId)
    {
        var channelKeyName = $"Channel_{channelId}";
        lock (GetPollLock(pollId))
        {
            var poll = _polls.GetById(pollId);
            if (poll == null || string.Equals(poll.ChannelId, channelId, StringComparison.Ordinal))
            {
                return;
            }

            bool modified = false;
            if (poll.SharedWithChannelIds != null &&
                poll.SharedWithChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0)
            {
                modified = true;
            }

            if (poll.EncryptedPollKeys != null && poll.EncryptedPollKeys.Remove(channelKeyName))
            {
                modified = true;
            }

            if (poll.EncryptedPollKeys != null &&
                poll.EncryptedPollKeys.ContainsKey("Escrow") &&
                !HasUnencryptedChannel(poll))
            {
                poll.EncryptedPollKeys.Remove("Escrow");
                modified = true;
            }

            if (modified)
            {
                _polls.Save(poll);
                BroadcastPollUpdated(poll);
            }
        }
    }

    public void ReEvaluatePollEncryptionForChannel(string channelId, string newChannelAesKey, string? requestingUserId = null, string? requestingUserPrivateKey = null)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(newChannelAesKey))
        {
            return;
        }

        var pollsInChannel = _polls.GetAll().Where(p => p.IsInChannel(channelId)).Select(p => p.Id).ToList();
        foreach (var pollId in pollsInChannel)
        {
            lock (GetPollLock(pollId))
            {
                var poll = _polls.GetById(pollId);
                if (poll == null || !poll.IsEncrypted)
                {
                    continue;
                }

                try
                {
                    var plainPollKey = ResolvePlainPollKey(poll, channelId, viewingChannelKey: null, requestingUserId, requestingUserPrivateKey);
                    if (string.IsNullOrEmpty(plainPollKey))
                    {
                        continue;
                    }

                    poll.EncryptedPollKeys ??= [];
                    if (poll.EncryptedPollKeys.Count == 0 && string.Equals(poll.ChannelId, channelId, StringComparison.Ordinal))
                    {
                        // Migrate legacy poll to DEK when re-evaluating encryption
                        var plainQ = _crypto.DecryptAes(poll.Question, plainPollKey);
                        var plainOpts = poll.Options.Select(o => _crypto.DecryptAes(o.Text, plainPollKey)).ToList();
                        var newDek = _crypto.GenerateAesKeyBase64();
                        poll.Question = _crypto.EncryptAes(plainQ, newDek);
                        for (int i = 0; i < poll.Options.Count; i++)
                        {
                            poll.Options[i].Text = _crypto.EncryptAes(plainOpts[i], newDek);
                        }
                        plainPollKey = newDek;
                    }

                    poll.EncryptedPollKeys[$"Channel_{channelId}"] = _crypto.EncryptAes(plainPollKey, newChannelAesKey);
                    if (!HasUnencryptedChannel(poll))
                    {
                        poll.EncryptedPollKeys.Remove("Escrow");
                    }

                    _polls.Save(poll);
                    BroadcastPollUpdated(poll);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to re-evaluate poll encryption for channel {ChannelId} on poll {PollId}", channelId, pollId);
                }
            }
        }
    }

    public void ReEvaluatePollDecryptionForChannel(string channelId, string oldChannelAesKey)
    {
        if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrWhiteSpace(oldChannelAesKey))
        {
            return;
        }

        var pollsInChannel = _polls.GetAll().Where(p => p.IsInChannel(channelId)).Select(p => p.Id).ToList();
        foreach (var pollId in pollsInChannel)
        {
            lock (GetPollLock(pollId))
            {
                var poll = _polls.GetById(pollId);
                if (poll == null || !poll.IsEncrypted)
                {
                    continue;
                }

                try
                {
                    string? plainPollKey = null;
                    bool isLegacy = poll.EncryptedPollKeys is not { Count: > 0 };
                    if (isLegacy && string.Equals(poll.ChannelId, channelId, StringComparison.Ordinal))
                    {
                        plainPollKey = oldChannelAesKey;
                    }
                    else if (poll.EncryptedPollKeys != null &&
                             poll.EncryptedPollKeys.TryGetValue($"Channel_{channelId}", out var wrappedKey))
                    {
                        plainPollKey = _crypto.DecryptAes(wrappedKey, oldChannelAesKey);
                        poll.EncryptedPollKeys.Remove($"Channel_{channelId}");
                    }

                    if (string.IsNullOrEmpty(plainPollKey))
                    {
                        continue;
                    }

                    bool hasAnyEncryptedChannel = GetPollChannelIds(poll)
                        .Select(id => _channels.GetById(id))
                        .Any(ch => ch != null && ch.IsEncrypted);

                    if (!hasAnyEncryptedChannel)
                    {
                        // All channels containing this poll are now unencrypted: decrypt poll in-place cleanly.
                        poll.Question = _crypto.DecryptAes(poll.Question, plainPollKey);
                        foreach (var opt in poll.Options)
                        {
                            opt.Text = _crypto.DecryptAes(opt.Text, plainPollKey);
                        }
                        poll.IsEncrypted = false;
                        poll.EncryptedPollKeys?.Clear();
                    }
                    else if (_escrowService?.IsEscrowAvailable == true && !string.IsNullOrEmpty(_escrowService.EscrowPublicKey))
                    {
                        poll.EncryptedPollKeys ??= [];
                        poll.EncryptedPollKeys["Escrow"] = _crypto.EncryptRsa(plainPollKey, _escrowService.EscrowPublicKey);
                    }

                    _polls.Save(poll);
                    BroadcastPollUpdated(poll);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to re-evaluate poll decryption for channel {ChannelId} on poll {PollId}", channelId, pollId);
                }
            }
        }
    }

    public static ChatPoll ClonePoll(ChatPoll poll)
    {
        return new ChatPoll
        {
            Id = poll.Id,
            ChannelId = poll.ChannelId,
            SharedWithChannelIds = poll.SharedWithChannelIds?.ToList() ?? [],
            CreatorId = poll.CreatorId,
            Question = poll.Question,
            AllowMultipleAnswers = poll.AllowMultipleAnswers,
            AllowAddOptions = poll.AllowAddOptions,
            IsAnonymous = poll.IsAnonymous,
            IsClosed = poll.IsClosed,
            IsEncrypted = poll.IsEncrypted,
            EncryptedPollKeys = poll.EncryptedPollKeys != null
                ? new Dictionary<string, string>(poll.EncryptedPollKeys, StringComparer.Ordinal)
                : [],
            CreatedAt = poll.CreatedAt,
            ExpiresAt = poll.ExpiresAt,
            Options = poll.Options.Select(o => new ChatPollOption
            {
                Id = o.Id,
                Text = o.Text,
                Emoji = o.Emoji,
                AddedByUserId = poll.IsAnonymous ? null : o.AddedByUserId,
                AnonymousVoteCount = poll.IsAnonymous ? o.VoteCount : 0,
                VoterIds = poll.IsAnonymous ? [] : o.VoterIds.ToList(),
                AnonymousVoterTokens = []
            }).ToList()
        };
    }

    private static void NormalizeAnonymousPollOptions(ChatPoll poll)
    {
        foreach (var opt in poll.Options)
        {
            opt.VoterIds.Clear();
            opt.AnonymousVoterTokens ??= [];
        }
    }

    private void ClearSingleChoiceVotesForUser(ChatPoll poll, string userId, string? excludeOptionId = null)
    {
        if (poll.AllowMultipleAnswers) return;

        foreach (var opt in poll.Options)
        {
            if (excludeOptionId != null && opt.Id == excludeOptionId) continue;

            if (poll.IsAnonymous)
            {
                var otherToken = ComputeAnonymousBallotToken(poll.Id, opt.Id, userId);
                if (opt.AnonymousVoterTokens.Remove(otherToken))
                {
                    opt.AnonymousVoteCount = Math.Max(0, Math.Max(opt.AnonymousVoteCount - 1, opt.AnonymousVoterTokens.Count));
                }
            }
            else
            {
                opt.VoterIds.Remove(userId);
            }
        }
    }

    private void BroadcastPollUpdated(ChatPoll poll)
    {
        var snapshot = ClonePoll(poll);
        _chatState.NotifyPollUpdated(snapshot);
    }
}
