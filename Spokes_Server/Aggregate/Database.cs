namespace Spokes_Server.Aggregate;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Modules;

/// <summary>
/// Authoritative database aggregate façade coordinating base domain contexts
/// (HrContext, CommunicationContext, CoreContext) plus any module-registered ISpokesDataContext
/// instances registered by optional add-on modules.
/// </summary>
public class Database
{
    public virtual HrContext HrContext { get; }
    public virtual CommunicationContext CommunicationContext { get; }
    public virtual CoreContext CoreContext { get; }

    private readonly IReadOnlyList<ISpokesDataContext> _additionalContexts;
    private readonly Spokes_Server.Core.Data.SequenceService? _sequenceService;

    // Directory & Calendar Bounded Context
    public virtual EmployeeRepository Employees => HrContext?.Employees!;
    public virtual TeamRepository Teams => HrContext?.Teams!;
    public virtual CalendarEventRepository CalendarEvents => HrContext?.CalendarEvents!;

    // Communication Bounded Context
    public virtual ChatChannelRepository ChatChannels => CommunicationContext?.ChatChannels!;
    public virtual ChatCategoryRepository ChatCategories => CommunicationContext?.ChatCategories!;
    public virtual ChatMessageRepository ChatMessages => CommunicationContext?.ChatMessages!;
    public virtual ChatReadStateRepository ChatReadStates => CommunicationContext?.ChatReadStates!;
    public virtual ReportedMessageRepository ReportedMessages => CommunicationContext?.ReportedMessages!;
    public virtual AlbumRepository Albums => CommunicationContext?.Albums!;
    public virtual PhysicalVoiceRoomRepository PhysicalVoiceRooms => CommunicationContext?.PhysicalVoiceRooms!;
    public virtual ChatPollRepository ChatPolls => CommunicationContext?.ChatPolls!;
    public virtual ArrivalCheckInRepository ArrivalCheckIns => CommunicationContext?.ArrivalCheckIns!;
    public virtual MeetingRoomRepository MeetingRooms => CommunicationContext?.MeetingRooms!;
    public virtual ChannelWebhookRepository ChannelWebhooks => CommunicationContext?.ChannelWebhooks!;
    public virtual BotIntegrationRepository BotIntegrations => CommunicationContext?.BotIntegrations!;
    public virtual OutgoingWebhookRepository OutgoingWebhooks => CommunicationContext?.OutgoingWebhooks!;

    // Core Bounded Context
    public virtual CompanyProfileRepository CompanyProfile => CoreContext?.CompanyProfile!;
    public virtual OpenIdAccountRepository OpenIdAccounts => CoreContext?.OpenIdAccounts!;
    public virtual ServerConfigRepository ServerConfigs => CoreContext?.ServerConfigs!;
    public virtual SystemConfigRepository SystemConfigs => CoreContext?.SystemConfigs!;
    public virtual DeviceSessionRepository DeviceSessions => CoreContext?.DeviceSessions!;
    public virtual DemoConfigRepository DemoConfigs => CoreContext?.DemoConfigs!;
    public virtual ExternalShareLinkRepository ExternalShareLinks => CoreContext?.ExternalShareLinks!;
    public virtual ExternalGuestSessionRepository ExternalGuestSessions => CoreContext?.ExternalGuestSessions!;
    public virtual SiloRepository Silos => CoreContext?.Silos!;
    public virtual SiloInviteLinkRepository SiloInviteLinks => CoreContext?.SiloInviteLinks!;
    public virtual SiloJoinRequestRepository SiloJoinRequests => CoreContext?.SiloJoinRequests!;

    // Decomposed Module Configurations
    public virtual ChatConfig ChatConfig => CommunicationContext?.GetChatConfig() ?? new ChatConfig();
    public virtual PushConfig PushConfig => CommunicationContext?.GetPushConfig() ?? new PushConfig();
    public virtual BrandingConfig Branding => CoreContext?.GetBranding() ?? new BrandingConfig();
    public virtual ContactConfig Contact => CoreContext?.GetContact() ?? new ContactConfig();
    public virtual ExternalShareConfig ExternalShare => CoreContext?.GetExternalShare() ?? new ExternalShareConfig();
    public virtual IntegrationsConfig Integrations => CommunicationContext?.GetIntegrationsConfig() ?? new IntegrationsConfig();

    /// <summary>
    /// Protected parameterless constructor strictly reserved for mock proxy frameworks (e.g. Moq).
    /// </summary>
    protected Database()
    {
        HrContext = null!;
        CommunicationContext = null!;
        CoreContext = null!;
        _additionalContexts = [];
    }

    [ActivatorUtilitiesConstructor]
    public Database(
        HrContext hrContext,
        CommunicationContext communicationContext,
        CoreContext coreContext,
        Spokes_Server.Core.Data.SequenceService? sequenceService = null,
        IEnumerable<ISpokesDataContext>? additionalContexts = null)
    {
        HrContext = hrContext;
        CommunicationContext = communicationContext;
        CoreContext = coreContext;
        _sequenceService = sequenceService;
        _additionalContexts = additionalContexts?
            .Where(c => c != null && !ReferenceEquals(c, hrContext) && !ReferenceEquals(c, communicationContext) && !ReferenceEquals(c, coreContext))
            .ToList() ?? [];
    }

    private bool _isInitialized;
    private readonly object _initLock = new();

    public event Action? OnInitialized;

    public virtual void Initialize()
    {
        lock (_initLock)
        {
            if (_isInitialized) return;
            _isInitialized = true;

            var initActions = new List<Action>
            {
                () => HrContext?.Initialize(),
                () => CommunicationContext?.Initialize(),
                () => CoreContext?.Initialize()
            };

            foreach (var extra in _additionalContexts)
            {
                var ctx = extra;
                initActions.Add(() => ctx.Initialize());
            }

            Parallel.Invoke([.. initActions]);
            OnInitialized?.Invoke();
        }
    }

    public virtual void ReloadAll()
    {
        lock (_initLock)
        {
            _sequenceService?.ReloadFromDisk();
            _isInitialized = false;
            Initialize();
        }
    }
}
