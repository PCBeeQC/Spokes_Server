using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;

using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Service that provides global chat notifications.
/// Shows snackbar notifications for new messages when user is not on the chat page.
/// Tracks unread message counts per channel using persistent read state timestamps.
/// </summary>
public class ChatNotificationService : IAsyncDisposable
{
    private readonly IUiNotificationPresenter _presenter;
    private readonly ChatStateService _chatState;
    private readonly ChatReadStateRepository _readStates;
    private readonly ChatMessageRepository _messages;
    private readonly ChatChannelRepository _channels;
    private readonly EmployeeRepository _employees;
    private readonly NotificationRecipientFilter _recipientFilter;
    private readonly IWebPushService _webPush;
    private readonly IChatChannelAccessService _chatAccess;
    private readonly ISoundService _soundService;
    private readonly UserCircuitContext? _circuitContext;
    private readonly PresenceStateService? _presenceState;
    private readonly IInAppNotificationDispatcher? _inAppDispatcher;
    private readonly ScopedKeystoreService? _scopedKeystore;
    private readonly IUserPrivacyService? _privacyService;
    private readonly TeamRepository? _teams;
    private readonly SiloRepository? _silos;
    private readonly SiloStateService? _siloState;
    private readonly ISiloJoinService? _siloJoinService;
    private readonly ISiloService? _siloService;
    private readonly AppLabelService? _appLabels;
    private readonly IChatProjectAccessProvider? _projectAccess;
    private readonly CompanyProfileRepository? _companyProfiles;
    private readonly ILogger<ChatNotificationService>? _logger;
    private readonly object _stateLock = new();
    private string? _currentUserId;
    private bool _isSubscribed;
    private bool _useDynamicChannelAccess;
    private HashSet<string> _subscribedChannels = new();

    // In-memory cache of unread counts (calculated from persistent read states)
    // _unreadByChannel: ALL unread messages for sidebar badge (even muted channels)
    private Dictionary<string, int> _unreadByChannel = new();
    // _notifiedByChannel: only messages that should trigger a notification (nav menu badge)
    private Dictionary<string, int> _notifiedByChannel = new();
    // Tracks channels whose current read state has already been persisted and push-cleared
    private readonly HashSet<string> _clearedPushChannels = new();

    /// <summary>
    /// Total notified-only unread count for the nav menu badge.
    /// Does NOT include muted channels or filtered-out messages.
    /// </summary>
    public int TotalUnreadCount
    {
        get
        {
            lock (_stateLock)
            {
                return _notifiedByChannel.Values.Sum();
            }
        }
    }
    public event Action? OnUnreadCountChanged;

    /// <summary>
    /// Runner for background tasks like silent push notifications. Defaults to Task.Run, but can be overridden for synchronous or deterministic execution.
    /// </summary>
    public Func<Func<Task>, Task> BackgroundTaskRunner { get; set; } = work => Task.Run(work);

    /// <summary>
    /// Tracks the most recent background task dispatched by this service (e.g. silent push notifications).
    /// Enables deterministic awaiting in test suites and synchronization seams.
    /// </summary>
    public Task? LastBackgroundTask { get; private set; }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ChatNotificationService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        IUiNotificationPresenter presenter,
        ChatStateService chatState,
        NotificationRecipientFilter recipientFilter,
        IWebPushService webPush,
        IChatChannelAccessService chatAccess,
        ISoundService soundService,
        UserCircuitContext circuitContext,
        PresenceStateService presenceState,
        IInAppNotificationDispatcher inAppDispatcher,
        ScopedKeystoreService scopedKeystore,
        ILogger<ChatNotificationService> logger,
        IUserPrivacyService privacyService,
        CoreContext coreContext,
        IChatProjectAccessProvider? projectAccess = null,
        SiloStateService? siloState = null,
        ISiloJoinService? siloJoinService = null,
        ISiloService? siloService = null,
        AppLabelService? appLabels = null)
        : this(
            presenter ?? throw new ArgumentNullException(nameof(presenter)),
            chatState ?? throw new ArgumentNullException(nameof(chatState)),
            (communicationContext ?? throw new ArgumentNullException(nameof(communicationContext))).ChatReadStates,
            communicationContext.ChatMessages,
            communicationContext.ChatChannels,
            (hrContext ?? throw new ArgumentNullException(nameof(hrContext))).Employees,
            recipientFilter ?? throw new ArgumentNullException(nameof(recipientFilter)),
            webPush ?? throw new ArgumentNullException(nameof(webPush)),
            chatAccess ?? throw new ArgumentNullException(nameof(chatAccess)),
            soundService ?? throw new ArgumentNullException(nameof(soundService)),
            circuitContext ?? throw new ArgumentNullException(nameof(circuitContext)),
            presenceState ?? throw new ArgumentNullException(nameof(presenceState)),
            inAppDispatcher ?? throw new ArgumentNullException(nameof(inAppDispatcher)),
            scopedKeystore ?? throw new ArgumentNullException(nameof(scopedKeystore)),
            logger ?? throw new ArgumentNullException(nameof(logger)),
            null,
            privacyService ?? throw new ArgumentNullException(nameof(privacyService)),
            hrContext.Teams,
            (coreContext ?? throw new ArgumentNullException(nameof(coreContext))).CompanyProfile,
            projectAccess,
            coreContext.Silos,
            siloState,
            siloJoinService,
            siloService,
            appLabels)
    {
    }

    internal ChatNotificationService(
        CommunicationContext communicationContext,
        HrContext hrContext,
        IUiNotificationPresenter presenter,
        ChatStateService chatState,
        NotificationRecipientFilter recipientFilter,
        IWebPushService webPush,
        IChatChannelAccessService chatAccess,
        ISoundService soundService,
        UserCircuitContext? circuitContext = null,
        PresenceStateService? presenceState = null,
        IInAppNotificationDispatcher? inAppDispatcher = null,
        ScopedKeystoreService? scopedKeystore = null,
        ILogger<ChatNotificationService>? logger = null,
        Func<Func<Task>, Task>? backgroundTaskRunner = null,
        IUserPrivacyService? privacyService = null,
        CoreContext? coreContext = null,
        IChatProjectAccessProvider? projectAccess = null)
        : this(
            presenter,
            chatState,
            communicationContext.ChatReadStates,
            communicationContext.ChatMessages,
            communicationContext.ChatChannels,
            hrContext.Employees,
            recipientFilter,
            webPush,
            chatAccess,
            soundService,
            circuitContext,
            presenceState,
            inAppDispatcher,
            scopedKeystore,
            logger,
            backgroundTaskRunner,
            privacyService,
            hrContext.Teams,
            coreContext?.CompanyProfile,
            projectAccess)
    {
    }

    internal ChatNotificationService(
        IUiNotificationPresenter presenter,
        ChatStateService chatState,
        ChatReadStateRepository readStates,
        ChatMessageRepository messages,
        ChatChannelRepository channels,
        EmployeeRepository employees,
        NotificationRecipientFilter recipientFilter,
        IWebPushService webPush,
        IChatChannelAccessService chatAccess,
        ISoundService soundService,
        UserCircuitContext? circuitContext = null,
        PresenceStateService? presenceState = null,
        IInAppNotificationDispatcher? inAppDispatcher = null,
        ScopedKeystoreService? scopedKeystore = null,
        ILogger<ChatNotificationService>? logger = null,
        Func<Func<Task>, Task>? backgroundTaskRunner = null,
        IUserPrivacyService? privacyService = null,
        TeamRepository? teams = null,
        CompanyProfileRepository? companyProfiles = null,
        IChatProjectAccessProvider? projectAccess = null,
        SiloRepository? silos = null,
        SiloStateService? siloState = null,
        ISiloJoinService? siloJoinService = null,
        ISiloService? siloService = null,
        AppLabelService? appLabels = null)
    {
        ArgumentNullException.ThrowIfNull(webPush);
        _presenter = presenter ?? NullUiNotificationPresenter.Instance;
        _chatState = chatState;
        _readStates = readStates;
        _messages = messages;
        _channels = channels;
        _employees = employees;
        _recipientFilter = recipientFilter;
        _webPush = webPush;
        _chatAccess = chatAccess;
        _soundService = soundService;
        _circuitContext = circuitContext;
        _presenceState = presenceState;
        _inAppDispatcher = inAppDispatcher;
        _scopedKeystore = scopedKeystore;
        _privacyService = privacyService;
        _teams = teams;
        _silos = silos;
        _siloState = siloState;
        _siloJoinService = siloJoinService;
        _siloService = siloService;
        _appLabels = appLabels;
        _companyProfiles = companyProfiles;
        _projectAccess = projectAccess;
        _logger = logger;
        if (backgroundTaskRunner != null)
        {
            BackgroundTaskRunner = backgroundTaskRunner;
        }
    }

    /// <summary>
    /// Checks whether in-app notifications (snackbars/audio) should be shown for this circuit.
    /// On mobile devices, notifications are strictly suppressed when the user is not actively viewing the app.
    /// </summary>
    private bool ShouldDisplayInAppNotification()
    {
        if (_circuitContext == null) return true;
        return _circuitContext.ShouldDisplayInAppNotification(_presenceState);
    }

    /// <summary>
    /// Get sidebar unread count for a channel (ALL messages, including muted).
    /// </summary>
    public int GetUnreadCount(string channelId)
    {
        lock (_stateLock)
        {
            return _unreadByChannel.TryGetValue(channelId, out var count) ? count : 0;
        }
    }

    /// <summary>
    /// Get notified unread count for a channel (only messages that triggered notifications).
    /// </summary>
    public int GetNotifiedUnreadCount(string channelId)
    {
        lock (_stateLock)
        {
            return _notifiedByChannel.TryGetValue(channelId, out var count) ? count : 0;
        }
    }

    public Task InitializeAsync(string userId) => InitializeAsync(userId, null);

    public Task InitializeAsync(string userId, IEnumerable<string>? channelIds)
    {
        bool initializedNow = false;
        lock (_stateLock)
        {
            if (_currentUserId != null) return Task.CompletedTask; // Already initialized

            _currentUserId = userId;
            _useDynamicChannelAccess = channelIds == null;
            if (channelIds != null)
            {
                _subscribedChannels = new HashSet<string>(channelIds, StringComparer.Ordinal);
            }

            if (!SyncSubscribedChannelsLocked())
            {
                _currentUserId = null;
                return Task.CompletedTask;
            }

            // Load unread counts without re-running channel topology sync a second time
            ReloadUnreadCountsLocked(syncChannels: false);

            // Subscribe to local events once
            if (!_isSubscribed)
            {
                _chatState.MessageReceived += OnMessageReceived;
                _chatState.MessageEdited += OnMessageEdited;
                _chatState.ModerationAlertReceived += OnModerationAlertReceived;
                _chatState.ChannelCreated += OnAccessTopologyChannelChanged;
                _chatState.ChannelUpdated += OnAccessTopologyChannelChanged;
                _employees.OnSaved += OnEmployeeUpdated;
                if (_teams != null)
                {
                    _teams.OnSaved += OnTeamChanged;
                    _teams.OnDeleted += OnTeamChanged;
                }
                if (_projectAccess != null)
                {
                    _projectAccess.OnProjectTopologyChanged += OnProjectTopologyChanged;
                }
                if (_companyProfiles != null)
                {
                    _companyProfiles.OnSaved += OnCompanyProfileSaved;
                }
                if (_silos != null)
                {
                    _silos.OnSaved += OnSiloChanged;
                    _silos.OnDeleted += OnSiloChanged;
                }
                if (_siloState != null)
                {
                    _siloState.JoinRequestCreated += OnSiloJoinRequestCreated;
                    _siloState.SiloCreationRequestCreated += OnSiloCreationRequestCreated;
                }
                if (_inAppDispatcher != null)
                {
                    _inAppDispatcher.OnNotificationDispatched += HandleInAppNotification;
                }
                _isSubscribed = true;
            }

            initializedNow = true;
        }

        if (initializedNow)
        {
            OnUnreadCountChanged?.Invoke();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Load unread counts for all subscribed channels based on persistent read state timestamps.
    /// </summary>
    public void ReloadUnreadCounts()
    {
        bool reloaded = false;
        lock (_stateLock)
        {
            if (_currentUserId == null) return;
            ReloadUnreadCountsLocked();
            reloaded = true;
        }

        if (reloaded)
        {
            OnUnreadCountChanged?.Invoke();
        }
    }

    private void OnAccessTopologyChannelChanged(ChatChannel _) => RefreshSubscribedChannelsAfterTopologyChange();

    private void OnEmployeeUpdated(Spokes_Server.Core.Models.HR.Employee emp)
    {
        string? activeUserId;
        lock (_stateLock)
        {
            activeUserId = _currentUserId;
        }
        if (activeUserId != null && string.Equals(emp.Id, activeUserId, StringComparison.Ordinal))
        {
            RefreshSubscribedChannelsAfterTopologyChange();
        }
    }

    private void OnTeamChanged(Spokes_Server.Core.Models.HR.Team _) => RefreshSubscribedChannelsAfterTopologyChange();

    private void OnProjectTopologyChanged() => RefreshSubscribedChannelsAfterTopologyChange();

    private void OnCompanyProfileSaved(Spokes_Server.Core.Models.Core.CompanyProfile _) => RefreshSubscribedChannelsAfterTopologyChange();

    private void OnSiloChanged(Silo _) => RefreshSubscribedChannelsAfterTopologyChange();

    private void OnSiloJoinRequestCreated(SiloJoinRequest request)
    {
        string? activeUserId;
        lock (_stateLock)
        {
            activeUserId = _currentUserId;
        }
        if (string.IsNullOrEmpty(activeUserId) || request == null) return;
        if (string.Equals(request.EmployeeId, activeUserId, StringComparison.Ordinal)) return;

        var viewer = _employees.GetById(activeUserId);
        if (viewer is not { IsActive: true, IsSuspended: false, IsBanned: false } || !viewer.ModerationNotificationsEnabled)
        {
            return;
        }

        string targetName = ResolveServerTargetName();
        if (!string.IsNullOrWhiteSpace(request.SiloId) && _silos != null)
        {
            var silo = _silos.GetById(request.SiloId);
            if (silo != null && !string.IsNullOrWhiteSpace(silo.Name))
            {
                targetName = silo.Name;
            }
        }

        bool canReview = _siloJoinService != null
            ? _siloJoinService.CanReviewRequest(viewer, request)
            : SiloAuthorizationHelper.CanReviewJoinRequest(viewer, request, _silos, _employees);

        if (!canReview || !ShouldDisplayInAppNotification()) return;

        var requester = string.IsNullOrWhiteSpace(request.DisplayName) ? "Someone" : request.DisplayName;
        _presenter.ShowJoinRequestAlert(requester, targetName, request.SiloId);
    }

    private void OnSiloCreationRequestCreated(SiloCreationRequest request)
    {
        string? activeUserId;
        lock (_stateLock)
        {
            activeUserId = _currentUserId;
        }
        if (string.IsNullOrEmpty(activeUserId) || request == null) return;
        if (string.Equals(request.RequesterEmployeeId, activeUserId, StringComparison.Ordinal)) return;

        var viewer = _employees.GetById(activeUserId);
        if (viewer is not { IsActive: true, IsSuspended: false, IsBanned: false } || !viewer.ModerationNotificationsEnabled)
        {
            return;
        }

        bool canReview = _siloService != null
            ? _siloService.CanManageAllSilos(viewer)
            : SiloAuthorizationHelper.CanManageAllSilos(viewer);

        if (!canReview || !ShouldDisplayInAppNotification()) return;

        var requester = string.IsNullOrWhiteSpace(request.RequesterDisplayName) ? "Someone" : request.RequesterDisplayName;
        var siloName = string.IsNullOrWhiteSpace(request.RequestedName) ? "New Silo" : request.RequestedName;
        _presenter.ShowSiloCreationRequestAlert(requester, siloName);
    }

    private string ResolveServerTargetName()
    {
        var configuredName = _companyProfiles?.Get()?.CompanyName?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            return configuredName;
        }

        var label = _appLabels?.Company?.Trim();
        return !string.IsNullOrWhiteSpace(label) ? label : "Server";
    }

    private void RefreshSubscribedChannelsAfterTopologyChange()
    {
        bool refreshed = false;
        lock (_stateLock)
        {
            if (_currentUserId == null) return;
            ReloadUnreadCountsLocked(syncChannels: true);
            refreshed = true;
        }

        if (refreshed)
        {
            OnUnreadCountChanged?.Invoke();
        }
    }

    private bool TryGetChatEligibleEmployee(string userId, out Spokes_Server.Core.Models.HR.Employee employee, out bool canViewArchive)
    {
        employee = _employees.GetById(userId)!;
        if (employee == null ||
            !employee.HasEffectivePermission(Spokes_Server.Core.Constants.AppPermissions.Chat.Use, allowSuspended: true))
        {
            canViewArchive = false;
            return false;
        }

        canViewArchive = employee.HasEffectivePermission(Spokes_Server.Core.Constants.AppPermissions.Chat.ViewArchive, allowSuspended: true);
        return true;
    }

    private bool HasAccessToSubscribedChannel(ChatChannel ch, Spokes_Server.Core.Models.HR.Employee employee, bool canViewArchive)
    {
        if (ch.IsArchived && !canViewArchive &&
            !(_chatAccess is IChatAuthorizationService chatAuth && chatAuth.CanUserViewArchivedChannel(ch, employee)))
        {
            return false;
        }

        return _useDynamicChannelAccess
            ? _chatAccess.CanUserAccessChannel(ch, employee)
            : (_chatAccess is not IChatAuthorizationService || _chatAccess.CanUserAccessChannel(ch, employee));
    }

    private bool SyncSubscribedChannelsLocked()
    {
        if (_currentUserId == null) return false;

        if (!TryGetChatEligibleEmployee(_currentUserId, out var employee, out bool canViewArchive))
        {
            _subscribedChannels.Clear();
            _unreadByChannel.Clear();
            _notifiedByChannel.Clear();
            _clearedPushChannels.Clear();
            return false;
        }

        if (_useDynamicChannelAccess)
        {
            var allowed = _chatAccess.GetChannelsForUser(_currentUserId);
            if (!canViewArchive)
            {
                allowed = allowed.Where(c => !c.IsArchived).ToList();
            }

            _subscribedChannels = new HashSet<string>(allowed.Select(c => c.Id));
        }
        else
        {
            _subscribedChannels.RemoveWhere(id =>
            {
                var ch = _channels.GetById(id);
                return ch == null || !HasAccessToSubscribedChannel(ch, employee, canViewArchive);
            });
        }

        foreach (var staleId in _unreadByChannel.Keys.Where(id => !_subscribedChannels.Contains(id)).ToList())
        {
            _unreadByChannel.Remove(staleId);
        }
        foreach (var staleId in _notifiedByChannel.Keys.Where(id => !_subscribedChannels.Contains(id)).ToList())
        {
            _notifiedByChannel.Remove(staleId);
        }
        _clearedPushChannels.RemoveWhere(id => !_subscribedChannels.Contains(id));

        return true;
    }

    private void ReloadUnreadCountsLocked(bool syncChannels = true)
    {
        if (_currentUserId == null) return;

        _unreadByChannel.Clear();
        _notifiedByChannel.Clear();
        if (syncChannels && !SyncSubscribedChannelsLocked())
        {
            return;
        }

        foreach (var channelId in _subscribedChannels)
        {
            var lastReadAt = _readStates.GetLastReadAt(_currentUserId, channelId);

            // Fast path: get unread count strictly from in-memory index without loading messages from disk
            var unreadCount = _messages.GetUnreadCountSince(channelId, lastReadAt, _currentUserId);

            if (unreadCount > 0)
            {
                _clearedPushChannels.Remove(channelId);

                // Always increment sidebar unread count (even muted channels)
                _unreadByChannel[channelId] = unreadCount;

                // Evaluate notification tier efficiently
                var channel = _channels.GetById(channelId);
                var notifLevel = channel != null
                    ? _readStates.GetNotificationLevel(_currentUserId, channel)
                    : _readStates.GetNotificationLevel(_currentUserId, channelId);

                if (notifLevel == ChatNotificationLevel.None)
                {
                    // Muted: 0 notified
                }
                else if (notifLevel != ChatNotificationLevel.Mentions)
                {
                    // "All": all unread messages trigger notification without loading bodies
                    _notifiedByChannel[channelId] = unreadCount;
                }
                else
                {
                    // "Mentions": inspect messages for specific mentions
                    var unreadMessages = _messages.GetUnreadMessagesSince(channelId, lastReadAt, _currentUserId);
                    int notifiedCount = 0;
                    foreach (var msg in unreadMessages)
                    {
                        if (ShouldNotifyForMessage(msg, _currentUserId))
                        {
                            notifiedCount++;
                        }
                    }

                    if (notifiedCount > 0)
                    {
                        _notifiedByChannel[channelId] = notifiedCount;
                    }
                }
            }
        }
    }

    private void OnMessageReceived(ChatMessage msg)
    {
        bool shouldNotify = false;
        lock (_stateLock)
        {
            if (string.IsNullOrEmpty(_currentUserId)) return;

            // Don't notify for own messages
            if (msg.SenderId == _currentUserId) return;

            if (!_subscribedChannels.Contains(msg.ChannelId))
            {
                return;
            }

            var targetChannel = _channels.GetById(msg.ChannelId);
            if (targetChannel == null ||
                !TryGetChatEligibleEmployee(_currentUserId, out var employee, out bool canViewArchive) ||
                !HasAccessToSubscribedChannel(targetChannel, employee, canViewArchive))
            {
                _subscribedChannels.Remove(msg.ChannelId);
                _unreadByChannel.Remove(msg.ChannelId);
                _notifiedByChannel.Remove(msg.ChannelId);
                _clearedPushChannels.Remove(msg.ChannelId);
                return;
            }

            // A new message arrived in this channel, so its read/push-cleared state is no longer current
            _clearedPushChannels.Remove(msg.ChannelId);

            // Don't count if user is on the chat page for this channel AND actively viewing
            var isOnThisChannel = _presenter.IsOnChatChannel(msg.ChannelId);
            bool isActivelyViewing = _circuitContext?.IsActivelyViewed == true;
            if (isOnThisChannel && isActivelyViewing) return;

            // Always increment sidebar unread count (even muted channels)
            if (!_unreadByChannel.ContainsKey(msg.ChannelId))
                _unreadByChannel[msg.ChannelId] = 0;
            _unreadByChannel[msg.ChannelId]++;

            // Increment the nav-menu notified count
            if (ShouldNotifyForMessage(msg, _currentUserId))
            {
                if (!_notifiedByChannel.ContainsKey(msg.ChannelId))
                    _notifiedByChannel[msg.ChannelId] = 0;
                _notifiedByChannel[msg.ChannelId]++;
            }

            shouldNotify = true;
        }

        if (shouldNotify)
        {
            OnUnreadCountChanged?.Invoke();
        }
    }

    /// <summary>
    /// Check if a message should trigger a notification based on the user's preference.
    /// </summary>
    private bool ShouldNotifyForMessage(ChatMessage msg, string? userId)
    {
        if (userId == null) return true;

        var channel = _channels.GetById(msg.ChannelId);
        var notifLevel = channel != null
            ? _readStates.GetNotificationLevel(userId, channel)
            : _readStates.GetNotificationLevel(userId, msg.ChannelId);

        if (notifLevel == ChatNotificationLevel.None)
            return false;

        if (notifLevel == ChatNotificationLevel.Mentions)
        {
            var user = _employees.GetById(userId);
            return _recipientFilter.IsUserMentioned(userId, user, msg);
        }

        return true; // "All"
    }

    private void OnModerationAlertReceived(ReportedMessage report)
    {
        string? currentUserId;
        lock (_stateLock)
        {
            currentUserId = _currentUserId;
        }
        if (currentUserId == null) return;

        var employee = _employees.GetById(currentUserId);
        var channel = ModerationAuthorizationHelper.ResolveReportChannel(report, _channels, _messages);
        if (ModerationAuthorizationHelper.CanViewReport(employee, report, channel, _chatAccess, _silos, _employees) &&
            employee!.ModerationNotificationsEnabled)
        {
            // Only show snackbar if they didn't report it themselves
            if (report.ReporterId == currentUserId) return;
            if (!ShouldDisplayInAppNotification()) return;

            var reporter = _employees.GetById(report.ReporterId);
            var reporterName = (reporter != null && (_privacyService == null || _privacyService.CanDiscoverUser(employee!, reporter)))
                ? reporter.FullName
                : "Someone";

            _presenter.ShowModerationAlert(reporterName, report.Reason);
        }
    }

    public Task MarkChannelAsReadAsync(string channelId)
    {
        string? userIdToClear;
        bool changed = false;

        lock (_stateLock)
        {
            if (_currentUserId == null) return Task.CompletedTask;

            var hasCachedUnread = (_unreadByChannel.TryGetValue(channelId, out var u) && u > 0) ||
                                  (_notifiedByChannel.TryGetValue(channelId, out var n) && n > 0);
            var lastReadAt = _readStates.GetLastReadAt(_currentUserId, channelId);
            var hasPersistedUnread = lastReadAt == DateTime.MinValue ||
                                     _messages.GetUnreadCountSince(channelId, lastReadAt, _currentUserId) > 0;
            var isFirstClearForState = _clearedPushChannels.Add(channelId);

            if (!hasCachedUnread && !hasPersistedUnread && !isFirstClearForState)
            {
                return Task.CompletedTask;
            }

            // Persist the read state while holding _stateLock so a concurrent ReloadUnreadCounts()
            // cannot read a stale LastReadAt and resurrect the cleared badge.
            var channel = _channels.GetById(channelId);
            _readStates.MarkAsRead(_currentUserId, channelId, channel?.ChannelType.ToString(), channel?.IsVoiceChannel ?? false);

            // Update both in-memory caches
            if (_unreadByChannel.ContainsKey(channelId) && _unreadByChannel[channelId] > 0)
            {
                _unreadByChannel[channelId] = 0;
                changed = true;
            }
            if (_notifiedByChannel.ContainsKey(channelId) && _notifiedByChannel[channelId] > 0)
            {
                _notifiedByChannel[channelId] = 0;
                changed = true;
            }

            userIdToClear = _currentUserId;
        }

        // Broadcast silent push to clear notifications on other devices in background
        LastBackgroundTask = BackgroundTaskRunner(async () =>
        {
            try
            {
                await _webPush.SendClearNotificationAsync(userIdToClear, channelId);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[ChatNotificationService] Silent push clear error: {Message}", ex.Message);
            }
        });

        if (changed) OnUnreadCountChanged?.Invoke();
        return Task.CompletedTask;
    }

    private void OnMessageEdited(ChatMessage msg)
    {
        if (msg.MessageType == ChatMessageType.CallInvite && msg.CallStatus != CallStatus.Active)
        {
            _ = _soundService.StopCallRingtoneAsync();
        }
    }

    private void HandleInAppNotification(InAppNotification notif)
    {
        string? currentUserId;
        lock (_stateLock)
        {
            currentUserId = _currentUserId;
        }
        if (string.IsNullOrEmpty(currentUserId) || notif.RecipientUserId != currentUserId) return;

        // Don't show snackbar if user is on the chat page for this channel AND actively viewing
        var isOnThisChannel = _presenter.IsOnChatChannel(notif.ChannelId);
        bool isActivelyViewing = _circuitContext?.IsActivelyViewed == true;
        if (isOnThisChannel && isActivelyViewing) return;

        // Only play in-app sound and display in-app snackbar if the user is actively viewing the app / circuit context permits
        if (ShouldDisplayInAppNotification())
        {
            if (!notif.IsSilent)
            {
                _ = _soundService.PlayNotificationSoundAsync(notif.Category);
            }

            var displayNotif = notif.IsEncrypted && _scopedKeystore?.IsUnlocked != true
                ? notif with { Content = notif.MaskedContent ?? "🔒 New Secure Message" }
                : notif;

            _presenter.ShowChatNotification(displayNotif);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_isSubscribed)
            {
                _chatState.MessageReceived -= OnMessageReceived;
                _chatState.MessageEdited -= OnMessageEdited;
                _chatState.ModerationAlertReceived -= OnModerationAlertReceived;
                _chatState.ChannelCreated -= OnAccessTopologyChannelChanged;
                _chatState.ChannelUpdated -= OnAccessTopologyChannelChanged;
                _employees.OnSaved -= OnEmployeeUpdated;
                if (_teams != null)
                {
                    _teams.OnSaved -= OnTeamChanged;
                    _teams.OnDeleted -= OnTeamChanged;
                }
                if (_projectAccess != null)
                {
                    _projectAccess.OnProjectTopologyChanged -= OnProjectTopologyChanged;
                }
                if (_companyProfiles != null)
                {
                    _companyProfiles.OnSaved -= OnCompanyProfileSaved;
                }
                if (_silos != null)
                {
                    _silos.OnSaved -= OnSiloChanged;
                    _silos.OnDeleted -= OnSiloChanged;
                }
                if (_siloState != null)
                {
                    _siloState.JoinRequestCreated -= OnSiloJoinRequestCreated;
                    _siloState.SiloCreationRequestCreated -= OnSiloCreationRequestCreated;
                }
                if (_inAppDispatcher != null)
                {
                    _inAppDispatcher.OnNotificationDispatched -= HandleInAppNotification;
                }
                _isSubscribed = false;
            }
            _currentUserId = null;
            _subscribedChannels.Clear();
            _unreadByChannel.Clear();
            _notifiedByChannel.Clear();
            _clearedPushChannels.Clear();
        }
        return ValueTask.CompletedTask;
    }
}
