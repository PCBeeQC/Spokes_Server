using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Services.Communication.Chat;

namespace Spokes_Server.Controllers;

/// <summary>
/// HTTP API backing the client-side emoji/GIF picker (<c>wwwroot/js/spokes-emoji-picker.js</c>).
/// Runs outside the Blazor circuit so opening, searching, and picking never pay WebSocket round trips.
///
/// Authorization: logged-in Spokes members only. The bare class-level <c>[Authorize]</c> applies the
/// fail-closed default policy (authenticated under the "Smart" scheme with an <c>EmployeeId</c> claim),
/// which rejects anonymous callers and ExternalShare guest principals. The second attribute additionally
/// requires the <c>Chat.Use</c> permission (honouring the Chat feature kill switch and suspension rules).
/// No action may opt out with <c>[AllowAnonymous]</c>.
/// </summary>
[Route("spokesapi/chat/picker")]
[ApiController]
[Authorize]
[Authorize(Policy = AppPermissions.Chat.Use)]
public class ChatPickerController : SpokesControllerBase
{
    public const int MaxGifQueryLength = 100;
    public const int MaxGifCursorLength = 512;

    private readonly ChatPickerPreferencesService _preferences;
    private readonly IGifSearchService _gifSearch;

    public ChatPickerController(ChatPickerPreferencesService preferences, IGifSearchService gifSearch)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _gifSearch = gifSearch ?? throw new ArgumentNullException(nameof(gifSearch));
    }

    [HttpGet("recents")]
    public IActionResult GetRecents()
    {
        var userId = CurrentEmployeeId();
        if (userId == null) return UnauthorizedError();

        var recents = _preferences.GetRecents(userId);
        return recents == null
            ? NotFoundError("Member not found.")
            : Ok(new ChatPickerRecentsDto(recents.Emojis, recents.Gifs));
    }

    [HttpPost("recents/emoji")]
    public IActionResult RecordEmoji([FromBody] ChatPickerRecentEmojiRequest request)
    {
        var userId = CurrentEmployeeId();
        if (userId == null) return UnauthorizedError();

        return MapRecordOutcome(_preferences.RecordEmoji(userId, request?.Emoji), "Invalid emoji.");
    }

    [HttpPost("recents/gif")]
    public IActionResult RecordGif([FromBody] ChatPickerRecentGifRequest request)
    {
        var userId = CurrentEmployeeId();
        if (userId == null) return UnauthorizedError();

        return MapRecordOutcome(_preferences.RecordGif(userId, request?.Url), "Invalid GIF URL.");
    }

    [HttpGet("gifs")]
    public async Task<IActionResult> SearchGifs(
        [FromQuery] string? q,
        [FromQuery] int offset = 0,
        [FromQuery] string? cursor = null,
        [FromQuery] bool append = false,
        CancellationToken cancellationToken = default)
    {
        var query = (q ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            return Ok(new ChatPickerGifSearchResponse([], false, string.Empty, 0));
        }

        if (query.Length > MaxGifQueryLength)
        {
            return BadRequestError($"Search text must be {MaxGifQueryLength} characters or fewer.", "QUERY_TOO_LONG");
        }

        if (cursor is { Length: > MaxGifCursorLength } || offset < 0)
        {
            return BadRequestError("Invalid paging parameters.", "INVALID_PAGING");
        }

        var result = await _gifSearch.SearchGifsAsync(query, offset, cursor, append, cancellationToken);
        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            return StatusCodeError(StatusCodes.Status502BadGateway, result.ErrorMessage, "GIF_SEARCH_UNAVAILABLE");
        }

        var items = result.Results
            .Select(r => new ChatPickerGifItem(r.Url, r.PreviewUrl, r.AspectRatio))
            .ToList();
        if (items.Count > 0)
        {
            Response.Headers.CacheControl = "private, max-age=300";
        }
        return Ok(new ChatPickerGifSearchResponse(items, result.HasMore, result.NextCursor ?? string.Empty, result.NewOffset));
    }

    private string? CurrentEmployeeId()
    {
        var id = User?.FindFirst("EmployeeId")?.Value;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private IActionResult MapRecordOutcome(ChatPickerRecordOutcome outcome, string invalidMessage) => outcome switch
    {
        ChatPickerRecordOutcome.Recorded => Success(),
        ChatPickerRecordOutcome.Invalid => BadRequestError(invalidMessage, "INVALID_VALUE"),
        ChatPickerRecordOutcome.Forbidden => ForbiddenError("Account is suspended or inactive.", "FORBIDDEN"),
        _ => NotFoundError("Member not found.")
    };
}

public sealed record ChatPickerRecentsDto(IReadOnlyList<string> Emojis, IReadOnlyList<string> Gifs);

public sealed record ChatPickerRecentEmojiRequest(string? Emoji);

public sealed record ChatPickerRecentGifRequest(string? Url);

public sealed record ChatPickerGifItem(string Url, string PreviewUrl, double? AspectRatio);

public sealed record ChatPickerGifSearchResponse(
    IReadOnlyList<ChatPickerGifItem> Results,
    bool HasMore,
    string NextCursor,
    int NextOffset);
