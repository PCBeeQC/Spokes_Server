using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Shared;

namespace Spokes_Server.Tests.Components.Shared;

public sealed class EmojiPickerButtonTests : BunitContext
{
    public EmojiPickerButtonTests()
    {
        Services.AddLocalization();
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void ClientIconButton_RendersZeroServerClickHandlers()
    {
        var cut = Render<ClientIconButton>(p => p
            .Add(x => x.Icon, Icons.Material.Filled.FormatBold)
            .Add(x => x.Size, Size.Small)
            .Add(x => x.Title, "Bold")
            .AddUnmatched("data-composer-format-prefix", "**"));

        var button = cut.Find("button");
        Assert.Equal("**", button.GetAttribute("data-composer-format-prefix"));
        Assert.False(button.HasAttribute("blazor:onclick"), "ClientIconButton must never bind a Blazor @onclick round-trip handler.");
    }

    [Fact]
    public void EmojiPickerButton_DispatchesEmojiAndGifCustomEvents_WithoutServerClickHandler()
    {
        string? pickedEmoji = "unset";
        string? pickedGif = null;

        var cut = Render<EmojiPickerButton>(p => p
            .Add(x => x.Mode, EmojiPickerMode.Insert)
            .Add(x => x.TargetId, "chat-message-input-desktop-")
            .Add(x => x.EnableGifs, true)
            .Add(x => x.Icon, Icons.Material.Filled.EmojiEmotions)
            .Add(x => x.OnEmojiSelected, e => pickedEmoji = e)
            .Add(x => x.OnGifSelected, url => pickedGif = url));

        var button = cut.Find("button");
        Assert.Equal("true", button.GetAttribute("data-spokes-emoji-trigger"));
        Assert.Equal("insert", button.GetAttribute("data-emoji-mode"));
        Assert.Equal("chat-message-input-desktop-", button.GetAttribute("data-emoji-target"));
        Assert.Equal("true", button.GetAttribute("data-emoji-gifs"));
        Assert.False(button.HasAttribute("blazor:onclick"), "Opening the picker must not dispatch a Blazor @onclick event.");

        button.TriggerEvent("onemojipicked", new EmojiPickedEventArgs { Emoji = "🎉" });
        Assert.Equal("🎉", pickedEmoji);

        button.TriggerEvent("onemojipicked", new EmojiPickedEventArgs { Emoji = null });
        Assert.Null(pickedEmoji);

        button.TriggerEvent("ongifpicked", new GifPickedEventArgs { Url = "https://media.example.test/wave.gif#ar=1.5" });
        Assert.Equal("https://media.example.test/wave.gif#ar=1.5", pickedGif);
    }
}
