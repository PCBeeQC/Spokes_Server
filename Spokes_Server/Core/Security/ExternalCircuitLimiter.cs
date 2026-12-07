using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Security;

/// <summary>
/// Tracks connected interactive Blazor Server circuits for both <c>ExternalShare</c> guests and
/// unauthenticated callers, releasing slots immediately across transport disconnects so retained
/// disconnected circuits cannot pin global capacity for hours.
/// </summary>
public sealed class ExternalCircuitLimiter : CircuitHandler
{
    public const int MaxExternalCircuitsPerGuestSession = 4;
    public const int MaxExternalCircuitsPerIp = 15;
    public const int MaxConcurrentAnonymousCircuits = 50;
    public const int MaxAnonymousCircuitsPerIp = 5;

    private static readonly object SlotLock = new();
    private static readonly Dictionary<string, (string SessionKey, string Ip)> ActiveExternalCircuits = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> ActiveAnonymousCircuits = new(StringComparer.Ordinal);

    private readonly AuthenticationStateProvider _authStateProvider;
    private readonly ExternalShareService _shareService;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<ExternalCircuitLimiter>? _logger;

    private bool _countedExternal;
    private bool _countedAnonymous;
    private string _capturedRemoteIp = "unknown";

    public static int ActiveCount
    {
        get { lock (SlotLock) return ActiveExternalCircuits.Count; }
    }

    public static int ActiveAnonymousCount
    {
        get { lock (SlotLock) return ActiveAnonymousCircuits.Count; }
    }

    public ExternalCircuitLimiter(
        AuthenticationStateProvider authStateProvider,
        ExternalShareService shareService,
        ILogger<ExternalCircuitLimiter>? logger = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _authStateProvider = authStateProvider;
        _shareService = shareService;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
        => OnCircuitOpenedForIdAsync(circuit.Id);

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        OnConnectionDownForId(circuit.Id);
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
        => OnConnectionUpForIdAsync(circuit.Id);

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        OnCircuitClosedForId(circuit.Id);
        return Task.CompletedTask;
    }

    internal async Task OnCircuitOpenedForIdAsync(string circuitId)
    {
        CaptureRemoteIpOnce();
        await AcquireSlotIfApplicableAsync(circuitId);
    }

    internal void OnConnectionDownForId(string circuitId) => ReleaseSlot(circuitId);

    internal Task OnConnectionUpForIdAsync(string circuitId)
    {
        CaptureRemoteIpOnce();
        return AcquireSlotIfApplicableAsync(circuitId);
    }

    internal void OnCircuitClosedForId(string circuitId) => ReleaseSlot(circuitId);

    internal static void ResetTrackingForTests()
    {
        lock (SlotLock)
        {
            ActiveExternalCircuits.Clear();
            ActiveAnonymousCircuits.Clear();
        }
    }

    private void CaptureRemoteIpOnce()
    {
        if (!string.Equals(_capturedRemoteIp, "unknown", StringComparison.Ordinal))
        {
            return;
        }

        var ip = _httpContextAccessor?.HttpContext?.Connection?.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(ip))
        {
            _capturedRemoteIp = ip;
        }
    }

    private async Task AcquireSlotIfApplicableAsync(string circuitId)
    {
        var authState = await _authStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;

        if (user?.Identity != null &&
            user.Identity.IsAuthenticated &&
            string.Equals(user.Identity.AuthenticationType, ExternalShareAuthConstants.SchemeName, StringComparison.Ordinal))
        {
            int globalLimit = Math.Max(1, _shareService.GetConfig().MaxConcurrentExternalCircuits);
            var guestSessionId = user.FindFirst(ExternalShareAuthConstants.ClaimGuestSessionId)?.Value;
            var shareId = user.FindFirst(ExternalShareAuthConstants.ClaimShareId)?.Value;
            var sessionKey = !string.IsNullOrWhiteSpace(guestSessionId)
                ? $"gs:{guestSessionId}"
                : $"sh:{shareId ?? circuitId}";

            AcquireTrackedSlot(
                ActiveExternalCircuits,
                circuitId,
                globalLimit,
                "[ExternalShare] Rejected external guest circuit {CircuitId}: global limit ({Limit}) reached.",
                "External guest connection capacity reached. Please try again shortly.",
                MaxExternalCircuitsPerIp,
                "[ExternalShare] Rejected external guest circuit {CircuitId}: per-IP limit ({Limit}) reached.",
                "External guest IP connection limit reached.",
                entry => entry.Item2,
                () => (sessionKey, _capturedRemoteIp),
                ref _countedExternal,
                entries =>
                {
                    if (entries.Count(e => string.Equals(e.Item1, sessionKey, StringComparison.Ordinal)) >= MaxExternalCircuitsPerGuestSession)
                    {
                        _logger?.LogWarning(
                            "[ExternalShare] Rejected external guest circuit {CircuitId}: per-session limit ({Limit}) reached.",
                            circuitId, MaxExternalCircuitsPerGuestSession);
                        throw new InvalidOperationException("External guest session connection limit reached.");
                    }
                });
            return;
        }

        if (user?.Identity?.IsAuthenticated != true)
        {
            AcquireTrackedSlot(
                ActiveAnonymousCircuits,
                circuitId,
                MaxConcurrentAnonymousCircuits,
                "[CircuitLimiter] Rejected anonymous circuit {CircuitId}: global anonymous limit ({Limit}) reached.",
                "Server connection capacity reached. Please try again shortly.",
                MaxAnonymousCircuitsPerIp,
                "[CircuitLimiter] Rejected anonymous circuit {CircuitId}: per-IP limit ({Limit}) reached.",
                "Too many unauthenticated connections from this address.",
                ip => ip,
                () => _capturedRemoteIp,
                ref _countedAnonymous);
        }
    }

    private void AcquireTrackedSlot<TEntry>(
        Dictionary<string, TEntry> table,
        string circuitId,
        int globalLimit,
        string globalLimitLog,
        string globalLimitError,
        int perIpLimit,
        string ipLimitLog,
        string ipLimitError,
        Func<TEntry, string> ipSelector,
        Func<TEntry> entryFactory,
        ref bool countedFlag,
        Action<IEnumerable<TEntry>>? extraValidation = null)
    {
        lock (SlotLock)
        {
            if (table.ContainsKey(circuitId))
            {
                countedFlag = true;
                return;
            }

            if (table.Count >= globalLimit)
            {
                _logger?.LogWarning(globalLimitLog, circuitId, globalLimit);
                throw new InvalidOperationException(globalLimitError);
            }

            extraValidation?.Invoke(table.Values);

            if (!string.Equals(_capturedRemoteIp, "unknown", StringComparison.Ordinal))
            {
                int ipCount = 0;
                foreach (var entry in table.Values)
                {
                    if (string.Equals(ipSelector(entry), _capturedRemoteIp, StringComparison.Ordinal))
                    {
                        ipCount++;
                    }
                }

                if (ipCount >= perIpLimit)
                {
                    _logger?.LogWarning(ipLimitLog, circuitId, perIpLimit);
                    throw new InvalidOperationException(ipLimitError);
                }
            }

            table[circuitId] = entryFactory();
            countedFlag = true;
        }
    }

    private void ReleaseSlot(string circuitId)
    {
        lock (SlotLock)
        {
            if (_countedExternal)
            {
                ActiveExternalCircuits.Remove(circuitId);
                _countedExternal = false;
            }

            if (_countedAnonymous)
            {
                ActiveAnonymousCircuits.Remove(circuitId);
                _countedAnonymous = false;
            }
        }
    }
}
