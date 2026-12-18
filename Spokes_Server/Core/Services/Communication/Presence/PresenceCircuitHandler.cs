using Microsoft.AspNetCore.Components.Server.Circuits;
using Spokes_Server.Core.Services.Communication;
using System.Threading;
using System.Threading.Tasks;

using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Collaboration;
using Spokes_Server.Core.Services.Communication.Chat;

namespace Spokes_Server.Core.Services.Communication.Presence;

/// <summary>
/// A scoped service that holds the current circuit's presence correlation data,
/// populated by the UI (e.g., MainLayout) during component initialization.
/// </summary>
public class UserCircuitContext
{
    public string CircuitInstanceId { get; } = Guid.NewGuid().ToString("N");
    public string? UserId { get; set; }
    public string? SessionId { get; set; }
    public string? SubscriptionId { get; set; }
    private string _deviceType = Core.Models.Core.DeviceType.Desktop;
    public string DeviceType
    {
        get => _deviceType;
        set
        {
            if (!string.Equals(_deviceType, value, StringComparison.OrdinalIgnoreCase))
            {
                _deviceType = value;
                NotifyDeviceTypeChanged();
            }
        }
    }

    public bool HasPushEnabled { get; set; }

    private bool _isCapacitorApp;
    public bool IsCapacitorApp
    {
        get => _isCapacitorApp;
        set
        {
            if (_isCapacitorApp != value)
            {
                _isCapacitorApp = value;
                NotifyDeviceTypeChanged();
            }
        }
    }

    public bool IsFocused { get; set; }
    public bool SupportsDesktopExternalAuth { get; set; }
    public bool IsIdle { get; set; }
    public bool IsConnected { get; set; } = true;
    public bool IsTerminated { get; set; }
    public bool CanRegisterPresence => IsConnected && !IsTerminated;

    private bool _isMobileViewport;
    public bool IsMobileViewport
    {
        get => _isMobileViewport;
        set
        {
            if (_isMobileViewport != value)
            {
                _isMobileViewport = value;
                NotifyDeviceTypeChanged();
            }
        }
    }

    public bool IsMobile => string.Equals(DeviceType, Core.Models.Core.DeviceType.Mobile, StringComparison.OrdinalIgnoreCase);
    public bool IsMobileLayout => IsMobileViewport;
    public bool IsActivelyViewed => CanRegisterPresence && IsFocused && !IsIdle;

    public event Action? OnFocusChanged;
    public void NotifyFocusChanged() => OnFocusChanged?.Invoke();

    public event Action? OnFocusHealed;
    public void NotifyFocusHealed() => OnFocusHealed?.Invoke();

    public event Func<Task>? OnGlobalSearchRequested;
    public Task InvokeGlobalSearchRequestedAsync() => OnGlobalSearchRequested?.Invoke() ?? Task.CompletedTask;

    public event Func<Task>? OnCircuitNotificationsDisposeRequested;
    public Task InvokeCircuitNotificationsDisposeRequestedAsync() => OnCircuitNotificationsDisposeRequested?.Invoke() ?? Task.CompletedTask;

    public event Action<bool>? OnChatChannelOpenChanged;
    public void NotifyChatChannelOpenChanged(bool isOpen) => OnChatChannelOpenChanged?.Invoke(isOpen);

    public event Action? OnDeviceTypeChanged;
    public void NotifyDeviceTypeChanged() => OnDeviceTypeChanged?.Invoke();

    public event Action? OnConnectionDown;
    public void NotifyConnectionDown() => OnConnectionDown?.Invoke();

    public event Action? OnConnectionUp;
    public void NotifyConnectionUp() => OnConnectionUp?.Invoke();

    public event Action? OnCircuitClosed;
    public void NotifyCircuitClosed() => OnCircuitClosed?.Invoke();

    /// <summary>
    /// Evaluates whether an in-app notification (snackbar / audio) should be displayed in this circuit.
    /// When push notifications are enabled (or on mobile devices), in-app notifications are strictly
    /// suppressed when the user is not actively viewing the app, preventing split-brain dual notifications.
    /// </summary>
    public bool ShouldDisplayInAppNotification(PresenceStateService? presenceState = null)
    {
        if (IsMobile || HasPushEnabled)
        {
            if (!IsActivelyViewed)
                return false;

            if (!string.IsNullOrEmpty(SubscriptionId) && presenceState != null)
            {
                if (!presenceState.IsConnectionActivelyViewed(SubscriptionId))
                    return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Listens to real-time SignalR circuit connectivity events to instantly update presence 
/// without waiting for the 3-minute Blazor circuit retention timeout. 
/// Mirrors Discord's immediate connection-drop detection.
/// </summary>
public class PresenceCircuitHandler : CircuitHandler
{
    private readonly PresenceStateService _presenceState;
    private readonly UserCircuitContext _circuitContext;
    private readonly IUserClientStateService _clientStateService;
    private readonly CollaborativeSessionService? _collaborativeSessions;

    public PresenceCircuitHandler(
        PresenceStateService presenceState,
        UserCircuitContext circuitContext,
        IUserClientStateService clientStateService,
        CollaborativeSessionService? collaborativeSessions = null)
    {
        _presenceState = presenceState;
        _circuitContext = circuitContext;
        _clientStateService = clientStateService;
        _collaborativeSessions = collaborativeSessions;
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _circuitContext.IsConnected = false;
        _circuitContext.IsFocused = false;

        // Immediately flag user as offline when websocket severs
        if (!string.IsNullOrEmpty(_circuitContext.SubscriptionId))
        {
            _presenceState.RemoveConnection(_circuitContext.SubscriptionId);
        }

        if (!string.IsNullOrEmpty(_circuitContext.UserId))
        {
            _clientStateService.StopActiveTyping(_circuitContext.UserId);
        }

        _collaborativeSessions?.HandleCircuitConnectionDown(_circuitContext.CircuitInstanceId);
        _circuitContext.NotifyConnectionDown();

        return circuit != null
            ? base.OnConnectionDownAsync(circuit, cancellationToken)
            : Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _circuitContext.IsConnected = false;
        _circuitContext.IsTerminated = true;
        _circuitContext.IsFocused = false;

        if (!string.IsNullOrEmpty(_circuitContext.SubscriptionId))
        {
            _presenceState.RemoveConnection(_circuitContext.SubscriptionId, markTerminated: true);
        }

        if (!string.IsNullOrEmpty(_circuitContext.UserId))
        {
            _clientStateService.StopActiveTyping(_circuitContext.UserId);
        }

        _collaborativeSessions?.HandleCircuitDisconnected(_circuitContext.CircuitInstanceId);
        _circuitContext.NotifyCircuitClosed();

        return circuit != null
            ? base.OnCircuitClosedAsync(circuit, cancellationToken)
            : Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (_circuitContext.IsTerminated)
        {
            _circuitContext.NotifyConnectionUp();

        return base.OnConnectionUpAsync(circuit, cancellationToken);
        }

        _circuitContext.IsConnected = true;

        // Re-establish presence instantly if the websocket reconnects after MainLayout has initialized
        // SubscriptionId, without waiting for the Blazor UI tree to deeply render and fire JS Interop again.
        // Avoid registering a fallback circuit.Id before OnAfterRenderAsync, which would create a duplicate
        // connection key and clobber initial focus/device state.
        if (!string.IsNullOrEmpty(_circuitContext.UserId) && !string.IsNullOrEmpty(_circuitContext.SubscriptionId))
        {
            _circuitContext.IsFocused = false;
            _presenceState.RegisterConnection(new ConnectionRegistrationOptions
            {
                UserId = _circuitContext.UserId,
                SubscriptionId = _circuitContext.SubscriptionId,
                DeviceType = _circuitContext.DeviceType,
                HasPushEnabled = _circuitContext.HasPushEnabled,
                IsCapacitorApp = _circuitContext.IsCapacitorApp,
                SessionId = _circuitContext.SessionId,
                IsFocused = false,
                IsReconnect = true,
                IsTransportAlive = () => _circuitContext.CanRegisterPresence
            });
        }
        // Note: Since they just reconnected, we cannot guarantee focus state. 
        // The browser's visibilitychange or focus event will correct this.
        // But we typically want to err on the side of giving them push notifications 
        // if we are unsure (PresenceTier changes will handle this).

        _circuitContext.NotifyConnectionUp();

        return base.OnConnectionUpAsync(circuit, cancellationToken);
    }
}
