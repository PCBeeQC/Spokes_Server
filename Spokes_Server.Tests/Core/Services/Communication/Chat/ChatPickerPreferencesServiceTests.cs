using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;

namespace Spokes_Server.Tests.Core.Services.Communication.Chat;

public class ChatPickerPreferencesServiceTests : TestDataTestBase
{
    private const string UserId = "user-alex";

    private readonly IConfiguration _config;
    private readonly DiskPersistenceService _persistence;
    private readonly EmployeeRepository _employees;
    private readonly ChatStateService _chatState;
    private readonly ChatPickerPreferencesService _service;

    public ChatPickerPreferencesServiceTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "DataPath", _testDataPath },
            { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        }).Build();
        _persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _employees = new EmployeeRepository(_persistence, _config);
        _employees.Save(new Employee { Id = UserId, FirstName = "Alex", LastName = "Tremblay", Email = "alex@example.test" });
        _chatState = new ChatStateService();
        _service = new ChatPickerPreferencesService(_employees, _chatState);
    }

    public override void Dispose()
    {
        _persistence.Dispose();
        base.Dispose();
    }

    [Fact]
    public void RecordEmoji_PromotesExistingEmojiToFrontWithoutDuplicates()
    {
        Assert.Equal(ChatPickerRecordOutcome.Recorded, _service.RecordEmoji(UserId, "😀"));
        Assert.Equal(ChatPickerRecordOutcome.Recorded, _service.RecordEmoji(UserId, "🎉"));
        Assert.Equal(ChatPickerRecordOutcome.Recorded, _service.RecordEmoji(UserId, "😀"));

        Assert.Equal(new[] { "😀", "🎉" }, _service.GetRecents(UserId)!.Emojis);
    }

    [Fact]
    public void RecordEmoji_CapsRecentEmojis()
    {
        var glyphs = Enumerable.Range(0, ChatPickerPreferencesService.MaxRecentEmojis + 5)
            .Select(i => char.ConvertFromUtf32(0x1F600 + i))
            .ToList();
        foreach (var glyph in glyphs)
        {
            _service.RecordEmoji(UserId, glyph);
        }

        var recents = _service.GetRecents(UserId)!.Emojis;
        Assert.Equal(ChatPickerPreferencesService.MaxRecentEmojis, recents.Count);
        Assert.Equal(glyphs[^1], recents[0]);
        Assert.DoesNotContain(glyphs[0], recents);
    }

    [Fact]
    public void RecordGif_PromotesAndCapsRecentGifs()
    {
        for (var i = 0; i < ChatPickerPreferencesService.MaxRecentGifs + 3; i++)
        {
            _service.RecordGif(UserId, $"https://media.example.test/gif-{i}.gif#ar=1.5");
        }
        _service.RecordGif(UserId, "https://media.example.test/gif-10.gif#ar=1.5");

        var gifs = _service.GetRecents(UserId)!.Gifs;
        Assert.Equal(ChatPickerPreferencesService.MaxRecentGifs, gifs.Count);
        Assert.Equal("https://media.example.test/gif-10.gif#ar=1.5", gifs[0]);
        Assert.Single(gifs, g => g == "https://media.example.test/gif-10.gif#ar=1.5");
    }

    [Fact]
    public async Task RecordedRecents_SurviveRepositoryReload()
    {
        _service.RecordEmoji(UserId, "👍");
        _service.RecordGif(UserId, "https://media.example.test/party.gif");
        await _persistence.FlushAllAsync();

        var reloaded = new EmployeeRepository(_persistence, _config);
        reloaded.LoadFromDisk();
        var employee = reloaded.GetById(UserId);

        Assert.NotNull(employee);
        Assert.Equal(new[] { "👍" }, employee!.RecentEmojis);
        Assert.Equal(new[] { "https://media.example.test/party.gif" }, employee.RecentGifs);
    }

    [Fact]
    public void Record_ForUnknownUser_ReturnsUserNotFound()
    {
        Assert.Equal(ChatPickerRecordOutcome.UserNotFound, _service.RecordEmoji("missing-user", "😀"));
        Assert.Equal(ChatPickerRecordOutcome.UserNotFound, _service.RecordGif("missing-user", "https://media.example.test/a.gif"));
        Assert.Null(_service.GetRecents("missing-user"));
    }

    [Theory]
    [InlineData("😀", true)]
    [InlineData("👨‍👩‍👧‍👦", true)]  // ZWJ family sequence
    [InlineData("1️⃣", true)]          // keycap sequence
    [InlineData("🇨🇦", true)]          // flag
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("hello", false)]       // plain words are not emoji
    [InlineData("😀 😀", false)]       // whitespace
    [InlineData("<img>😀", false)]     // markup
    [InlineData("12", false)]          // ASCII only
    [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀", false)] // longer than the cap
    public void RecordEmoji_ValidatesInput(string? emoji, bool expectedValid)
    {
        var outcome = _service.RecordEmoji(UserId, emoji);

        Assert.Equal(expectedValid ? ChatPickerRecordOutcome.Recorded : ChatPickerRecordOutcome.Invalid, outcome);
        if (!expectedValid)
        {
            Assert.Empty(_service.GetRecents(UserId)!.Emojis);
        }
    }

    [Theory]
    [InlineData("https://static.klipy.test/abc.gif", true)]
    [InlineData("https://media.example.test/abc.webp#ar=1.77", true)]
    [InlineData("http://media.example.test/abc.gif", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/spokesapi/files/abc.gif", false)]
    [InlineData("https://media.example.test/a b.gif", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RecordGif_ValidatesInput(string? url, bool expectedValid)
    {
        var outcome = _service.RecordGif(UserId, url);

        Assert.Equal(expectedValid ? ChatPickerRecordOutcome.Recorded : ChatPickerRecordOutcome.Invalid, outcome);
    }

    [Fact]
    public void RecordGif_RejectsUrlsLongerThanCap()
    {
        var url = "https://media.example.test/" + new string('a', ChatPickerPreferencesService.MaxGifUrlLength);

        Assert.Equal(ChatPickerRecordOutcome.Invalid, _service.RecordGif(UserId, url));
    }

    [Fact]
    public void RecordEmoji_FiresScopedEventAfterSave_AndDoesNotFireEmployeeOnSavedStorm()
    {
        int repoOnSavedCount = 0;
        _employees.OnSaved += _ => repoOnSavedCount++;

        string? notifiedUserId = null;
        IReadOnlyList<string>? notifiedEmojis = null;
        IReadOnlyList<string>? persistedAtEventTime = null;
        _chatState.RecentEmojisChanged += (uid, emojis) =>
        {
            notifiedUserId = uid;
            notifiedEmojis = emojis;
            persistedAtEventTime = _employees.GetById(uid)!.RecentEmojis.ToList();
        };

        var outcome = _service.RecordEmoji(UserId, "🚀");

        Assert.Equal(ChatPickerRecordOutcome.Recorded, outcome);
        Assert.Equal(0, repoOnSavedCount);
        Assert.Equal(UserId, notifiedUserId);
        Assert.Equal(new[] { "🚀" }, notifiedEmojis);
        Assert.Equal(new[] { "🚀" }, persistedAtEventTime);
    }

    [Fact]
    public void RecordGif_DoesNotFireEmployeeOnSavedOrRecentEmojisEvent()
    {
        int repoOnSavedCount = 0;
        int emojiEventCount = 0;
        _employees.OnSaved += _ => repoOnSavedCount++;
        _chatState.RecentEmojisChanged += (_, _) => emojiEventCount++;

        var outcome = _service.RecordGif(UserId, "https://media.example.test/wave.gif");

        Assert.Equal(ChatPickerRecordOutcome.Recorded, outcome);
        Assert.Equal(0, repoOnSavedCount);
        Assert.Equal(0, emojiEventCount);
    }
}
