namespace Spokes_Server.Aggregate.Contexts;

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Modules;

public class CommunicationContext : ISpokesDataContext
{
    private readonly CompanyProfileRepository? _companyProfile;

    public virtual ChatChannelRepository ChatChannels { get; }
    public virtual ChatCategoryRepository ChatCategories { get; }
    public virtual ChatMessageRepository ChatMessages { get; }
    public virtual ChatReadStateRepository ChatReadStates { get; }
    public virtual ReportedMessageRepository ReportedMessages { get; }
    public virtual AlbumRepository Albums { get; }
    public virtual PhysicalVoiceRoomRepository PhysicalVoiceRooms { get; }
    public virtual ChatPollRepository ChatPolls { get; }
    public virtual MeetingRoomRepository MeetingRooms { get; }

    protected CommunicationContext()
    {
        ChatChannels = null!;
        ChatCategories = null!;
        ChatMessages = null!;
        ChatReadStates = null!;
        ReportedMessages = null!;
        Albums = null!;
        PhysicalVoiceRooms = null!;
        ChatPolls = null!;
        MeetingRooms = null!;
    }

    [ActivatorUtilitiesConstructor]
    public CommunicationContext(
        ChatChannelRepository chatChannels,
        ChatCategoryRepository chatCategories,
        ChatMessageRepository chatMessages,
        ChatReadStateRepository chatReadStates,
        ReportedMessageRepository reportedMessages,
        AlbumRepository albums,
        CompanyProfileRepository? companyProfile = null,
        PhysicalVoiceRoomRepository? physicalVoiceRooms = null,
        ChatPollRepository? chatPolls = null,
        MeetingRoomRepository? meetingRooms = null)
    {
        ChatChannels = chatChannels;
        ChatCategories = chatCategories;
        ChatMessages = chatMessages;
        ChatReadStates = chatReadStates;
        ReportedMessages = reportedMessages;
        Albums = albums;
        PhysicalVoiceRooms = physicalVoiceRooms!;
        ChatPolls = chatPolls!;
        MeetingRooms = meetingRooms!;
        _companyProfile = companyProfile;
    }

    public virtual ChatConfig GetChatConfig() => _companyProfile?.GetChat() ?? new ChatConfig();
    public virtual PushConfig GetPushConfig() => _companyProfile?.GetPush() ?? new PushConfig();

    public virtual ChatConfig ChatConfig => GetChatConfig();
    public virtual PushConfig PushConfig => GetPushConfig();

    public virtual void Initialize()
    {
        Parallel.Invoke(
            () => ChatChannels.LoadFromDisk(),
            () => ChatCategories.LoadFromDisk(),
            () => ChatMessages.LoadFromDisk(),
            () => ChatReadStates.LoadFromDisk(),
            () => ReportedMessages.LoadFromDisk(),
            () => Albums.LoadFromDisk(),
            () => PhysicalVoiceRooms?.LoadFromDisk(),
            () => ChatPolls?.LoadFromDisk(),
            () => MeetingRooms?.LoadFromDisk()
        );

        ChatChannels.GetOrCreateDefaultGeneral();
        ChatCategories.EnsureDefaultCategories();
        ChatChannels.ReconcileChannelActivityTimestamps(ChatMessages);
    }
}
