using Microsoft.AspNetCore.Components;

namespace Spokes_Server.Components.Shared;

/// <summary>
/// Custom Blazor events raised by the client-side emoji picker (<c>wwwroot/js/spokes-emoji-picker.js</c>)
/// on its trigger element. The class name MUST be <c>EventHandlers</c> so the Razor compiler recognizes
/// the <see cref="EventHandlerAttribute"/> declarations. Registered in the browser by
/// <c>spokes-boot.js</c> (<c>Blazor.registerCustomEventType</c>) before the first interactive render.
/// </summary>
[EventHandler("onemojipicked", typeof(EmojiPickedEventArgs), enableStopPropagation: true, enablePreventDefault: true)]
[EventHandler("ongifpicked", typeof(GifPickedEventArgs), enableStopPropagation: true, enablePreventDefault: true)]
public static class EventHandlers
{
}

/// <summary>An emoji was picked; <see cref="Emoji"/> is null when the user chose "Remove Emoji".</summary>
public class EmojiPickedEventArgs : EventArgs
{
    public string? Emoji { get; set; }
}

/// <summary>A GIF was picked; <see cref="Url"/> may carry an <c>#ar=</c> aspect-ratio fragment.</summary>
public class GifPickedEventArgs : EventArgs
{
    public string Url { get; set; } = string.Empty;
}

/// <summary>How the client-side emoji picker delivers an emoji pick.</summary>
public enum EmojiPickerMode
{
    /// <summary>Dispatches a Blazor <c>@onemojipicked</c> custom event on the trigger button and closes.</summary>
    Event,
    /// <summary>Inserts the emoji directly at the caret of <c>TargetId</c> in the browser (0 RTT, stays open).</summary>
    Insert
}

/// <summary>How the client-side emoji picker is presented relative to its trigger.</summary>
public enum EmojiPickerPresentation
{
    /// <summary>Anchored popover on wide viewports, centered sheet on narrow (mobile) viewports.</summary>
    Auto,
    /// <summary>Popover anchored to the trigger button.</summary>
    Anchored,
    /// <summary>Centered sheet with a dimmed backdrop (mobile).</summary>
    Sheet
}
