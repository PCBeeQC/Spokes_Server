namespace Spokes_Server.Core.Security;

public static class IntegrationAuthConstants
{
    public const string SchemeName = "IntegrationBot";
    public const string BotPolicy = "IntegrationBotAccess";

    public const string ClaimBotId = "BotId";
    public const string ClaimBotHandle = "BotHandle";
    public const string ClaimBotScope = "BotScope";
    public const string ItemBotTokenHash = "Spokes.IntegrationBotTokenHash";
}
