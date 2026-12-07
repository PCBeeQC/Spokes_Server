using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Communication.Chat;

/// <summary>
/// Domain service interface for querying channel memberships and accessible channels for users.
/// </summary>
public interface IChatChannelAccessService
{
    List<ChatChannel> GetChannelsForUser(string userId);
    List<string> GetUsersForChannel(string channelId);
}

public static class ChatChannelAccessServiceExtensions
{
    public static bool CanUserAccessChannel(
        this IChatChannelAccessService accessService,
        ChatChannel? channel,
        Employee? user)
    {
        if (accessService == null || channel == null || user == null)
        {
            return false;
        }

        if (accessService is IChatAuthorizationService auth)
        {
            return auth.CanUserAccessChannel(channel, user);
        }

        return accessService.GetChannelsForUser(user.Id)
            .Any(c => string.Equals(c.Id, channel.Id, StringComparison.Ordinal));
    }
}
