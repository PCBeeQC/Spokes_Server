namespace Spokes_Server.Core.Security;

/// <summary>
/// Shared constants for internal headless document renderer authentication guards.
/// </summary>
public static class SpokesInternalAuthConstants
{
    public const string SystemRendererId = "system-renderer";
    public const string HeadlessRendererName = "Headless Renderer";
    public const string DocumentExportScope = "DocumentExport";
    public const string InternalRendererClaimType = "Spokes_InternalRenderer";
    public const string RenderScopeClaimType = "RenderScope";
}
