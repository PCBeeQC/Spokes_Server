using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Components.Pages.Chat;

/// <summary>
/// Executes the real client-side emoji picker module (wwwroot/js/spokes-emoji-picker.js) in Node.js
/// against the real wwwroot/data/emoji.json dataset to defend search, ":shortcode" autocomplete and
/// recents behaviour that no longer runs on the server.
/// </summary>
public sealed class EmojiPickerJsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task EmojiPickerJs_SearchAutocompleteAndRecents_BehaveCorrectly()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var modulePath = Path.Combine(serverRoot, "wwwroot", "js", "spokes-emoji-picker.js");
        var dataPath = Path.Combine(serverRoot, "wwwroot", "data", "emoji.json");
        Assert.True(File.Exists(modulePath), $"Missing {modulePath}");
        Assert.True(File.Exists(dataPath), $"Missing {dataPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_emoji_picker_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        File.Copy(modulePath, Path.Combine(tempDir, "spokes-emoji-picker.js"));
        File.Copy(dataPath, Path.Combine(tempDir, "emoji.json"));

        const string runnerScript = """
            import assert from 'node:assert/strict';
            import { readFileSync } from 'node:fs';

            const mod = await import('./spokes-emoji-picker.js');
            const index = mod.buildEmojiIndex(JSON.parse(readFileSync('./emoji.json', 'utf8')));

            // 1. Index keeps gemoji categories and searches description, aliases and tags.
            assert.ok(index.categories.some(c => c.name === 'Smileys & Emotion'));
            assert.ok(mod.searchEmojis(index, 'grinning').includes('😀'), 'description/alias match');
            assert.ok(mod.searchEmojis(index, 'happy').includes('😀'), 'tag match');
            assert.ok(mod.searchEmojis(index, 'GRINNING').includes('😀'), 'case-insensitive');
            assert.deepEqual(mod.searchEmojis(index, ''), []);
            assert.equal(mod.searchEmojis(index, 'smile', 3).length, 3, 'limit is honoured');
            assert.deepEqual(mod.searchEmojis(index, 'zzzz-not-an-emoji'), []);
            assert.equal(mod.emojiShortcode(index, '😀'), ':grinning:');

            // 2. ":query" token detection (colon at start or after whitespace, >= 2 chars, no spaces).
            assert.deepEqual(mod.findEmojiAutocompleteToken(':sm', 3), { start: 0, end: 3, query: 'sm' });
            assert.deepEqual(mod.findEmojiAutocompleteToken('hello :Smi', 10), { start: 6, end: 10, query: 'smi' });
            assert.equal(mod.findEmojiAutocompleteToken('hello :s', 8), null, 'needs two characters');
            assert.equal(mod.findEmojiAutocompleteToken('x:smile', 7), null, 'colon inside a word');
            assert.equal(mod.findEmojiAutocompleteToken('time 10:30', 10), null, 'clock times are not tokens');
            assert.equal(mod.findEmojiAutocompleteToken(':smile done', 11), null, 'token ended by a space');
            assert.deepEqual(mod.findEmojiAutocompleteToken('a :smi b', 6), { start: 2, end: 6, query: 'smi' }, 'caret in the middle');

            // 3. Applying a suggestion replaces only the token and keeps text after the caret.
            const text = 'hi :smi there';
            const token = mod.findEmojiAutocompleteToken(text, 7);
            assert.deepEqual(mod.applyEmojiAutocomplete(text, token, '😄'), { text: 'hi 😄 there', caret: 5 });
            const tail = mod.applyEmojiAutocomplete(':sm', mod.findEmojiAutocompleteToken(':sm', 3), '😄');
            assert.deepEqual(tail, { text: '😄 ', caret: 3 });

            // 4. Recents: promote to front, de-duplicate, cap.
            assert.deepEqual(mod.promoteRecent(['a', 'b', 'c'], 'b', 27), ['b', 'a', 'c']);
            assert.deepEqual(mod.promoteRecent(['a', 'b', 'c'], 'd', 3), ['d', 'a', 'b']);
            assert.deepEqual(mod.promoteRecent(null, 'x', 5), ['x']);

            // 5. GIF search normalization, auto-search min-length guard, and bounded LRU/TTL cache.
            assert.equal(mod.normalizeGifQuery('  Happy   Cat  '), 'happy cat');
            assert.equal(mod.shouldAutoSearchGif(''), false);
            assert.equal(mod.shouldAutoSearchGif(' a '), false);
            assert.equal(mod.shouldAutoSearchGif('ok'), true);
            assert.equal(mod.shouldAutoSearchGif('  hi  '), true);

            const gifCache = mod.createGifSearchCache(2, 1000);
            gifCache.set('cat|p1', { results: [{ url: 'https://cdn.example.test/1.webp' }] }, 100);
            gifCache.set('dog|p1', { results: [{ url: 'https://cdn.example.test/2.webp' }] }, 200);
            // Touch 'cat|p1' so 'dog|p1' becomes the oldest entry before eviction.
            assert.deepEqual(gifCache.get('cat|p1', 300), { results: [{ url: 'https://cdn.example.test/1.webp' }] });
            gifCache.set('fox|p1', { results: [{ url: 'https://cdn.example.test/3.webp' }] }, 400);
            assert.equal(gifCache.size, 2);
            assert.equal(gifCache.get('dog|p1', 500), null, 'least-recently-used entry evicted');
            assert.ok(gifCache.get('cat|p1', 500), 'recently used entry kept');
            assert.equal(gifCache.get('cat|p1', 1200), null, 'expired entry returns null');

            console.log('EMOJI_PICKER_JS_OK');
            """;

        var runnerPath = Path.Combine(tempDir, "runner.mjs");
        await File.WriteAllTextAsync(runnerPath, runnerScript, Encoding.UTF8);

        var psi = new ProcessStartInfo("node", runnerPath)
        {
            WorkingDirectory = tempDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node runner failed ({proc.ExitCode}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("EMOJI_PICKER_JS_OK", stdout);
    }
}
