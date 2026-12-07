namespace Spokes_Server.Core.Security;

/// <summary>
/// Canonical constants for the physically isolated ExternalShare authentication scheme,
/// cookies, claims, and authorization policies.
/// </summary>
public static class ExternalShareAuthConstants
{
    public const string SchemeName = "ExternalShare";
    public const string CookieName = "Spokes_Share_Session";
    public const string HeaderName = "X-Spokes-Share-Token";
    public const string GuestPrefsCookieName = "Spokes_Guest_Prefs";

    public const string ClaimShareId = "ShareId";
    public const string ClaimGuestSessionId = "ShareGuestSessionId";
    public const string ClaimResourceType = "ShareResourceType";
    public const string ClaimResourceId = "ShareResourceId";
    public const string ClaimCapability = "ShareCapability";

    /// <summary>
    /// Requires a live authenticated <see cref="SchemeName"/> guest session.
    /// </summary>
    public const string SessionPolicy = "ExternalShare.Session";

    /// <summary>
    /// Requires a live authenticated <see cref="SchemeName"/> guest session authorized
    /// for the <c>meeting:join</c> capability on the route's <c>shareId</c>.
    /// </summary>
    public const string MeetingJoinPolicy = "ExternalShare.MeetingJoin";
}
