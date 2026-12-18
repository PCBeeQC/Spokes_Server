using System;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Services.Silos;

/// <summary>
/// Singleton in-process event bus broadcasting live Silo topology, membership,
/// invite link, and join request updates to active Blazor Server circuits.
/// </summary>
public class SiloStateService
{
    public event Action<Silo>? SiloChanged;
    public event Action<string>? SiloDeleted;
    public event Action? SiloOrdersChanged;
    public event Action<string, string>? SiloMembershipChanged;
    public event Action<SiloJoinRequest>? JoinRequestChanged;
    public event Action<SiloJoinRequest>? JoinRequestCreated;
    public event Action<SiloCreationRequest>? SiloCreationRequestChanged;
    public event Action<SiloCreationRequest>? SiloCreationRequestCreated;
    public event Action<SiloInviteLink>? InviteLinkChanged;

    public void NotifySiloChanged(Silo silo) => SiloChanged?.Invoke(silo);
    public void NotifySiloDeleted(string siloId) => SiloDeleted?.Invoke(siloId);
    public void NotifySiloOrdersChanged() => SiloOrdersChanged?.Invoke();
    public void NotifyMembershipChanged(string siloId, string employeeId) => SiloMembershipChanged?.Invoke(siloId, employeeId);
    public void NotifyJoinRequestCreated(SiloJoinRequest request)
    {
        JoinRequestCreated?.Invoke(request);
        JoinRequestChanged?.Invoke(request);
    }
    public void NotifyJoinRequestChanged(SiloJoinRequest request) => JoinRequestChanged?.Invoke(request);
    public void NotifySiloCreationRequestCreated(SiloCreationRequest request)
    {
        SiloCreationRequestCreated?.Invoke(request);
        SiloCreationRequestChanged?.Invoke(request);
    }
    public void NotifySiloCreationRequestChanged(SiloCreationRequest request) => SiloCreationRequestChanged?.Invoke(request);
    public void NotifyInviteLinkChanged(SiloInviteLink link) => InviteLinkChanged?.Invoke(link);
}
