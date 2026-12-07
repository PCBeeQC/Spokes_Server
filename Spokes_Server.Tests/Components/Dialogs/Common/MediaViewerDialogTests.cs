using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Components.Dialogs.Common;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Components.UI;

namespace Spokes_Server.Tests.Components.Dialogs.Common;

public class MediaViewerDialogTests : BunitContext
{
    public MediaViewerDialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Dialog)> OpenMediaViewerAsync(
        List<LightboxMediaItem> items,
        int initialIndex = 0)
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var parameters = new DialogParameters
        {
            { nameof(MediaViewerDialog.MediaList), items },
            { nameof(MediaViewerDialog.InitialIndex), initialIndex }
        };

        var dialog = await provider.InvokeAsync(() => dialogService.ShowAsync<MediaViewerDialog>("Media Lightbox", parameters));
        return (provider, dialog);
    }

    [Fact]
    public async Task InitialImageRender_HidesUnloadedImageAtZeroOpacity_AndShowsSpinner()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "vacation.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/vacation.jpg?t=tok1",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        var img = provider.Find("img#lightbox-image");
        Assert.Equal("/spokesapi/files/albums/alb-1/vacation.jpg?t=tok1", img.GetAttribute("data-media-src"));
        Assert.Equal("lightbox", img.GetAttribute("data-media-priority"));
        Assert.Null(img.GetAttribute("src"));
        Assert.Contains("lightbox-img-loading", img.ClassList);
        Assert.DoesNotContain("lightbox-img-loaded", img.ClassList);
        Assert.DoesNotContain("lightbox-img-error", img.ClassList);

        Assert.Single(provider.FindAll(".lightbox-spinner"));
        Assert.Empty(provider.FindAll(".lightbox-error-state"));

        // Ensure CSS hides unloaded/errored img completely (never opacity: 0.5 which flashes broken-image icon)
        var styleText = provider.Find("style").TextContent;
        Assert.DoesNotContain("opacity: 0.5", styleText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".lightbox-img-loading", styleText, StringComparison.Ordinal);
        Assert.Contains("opacity: 0;", styleText, StringComparison.Ordinal);
        Assert.Contains(".lightbox-img-base[data-loaded=\"true\"]", styleText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnImageLoaded_TransitionsToLoadedClass_AndRemovesSpinner()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "photo.png",
                FilePath = "/spokesapi/files/chat/ch-1/photo.png?t=tok1",
                ContentType = "image/png"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        await provider.Find("img#lightbox-image").LoadAsync();

        var img = provider.Find("img#lightbox-image");
        Assert.Contains("lightbox-img-loaded", img.ClassList);
        Assert.DoesNotContain("lightbox-img-loading", img.ClassList);
        Assert.DoesNotContain("lightbox-img-error", img.ClassList);
        Assert.Empty(provider.FindAll(".lightbox-spinner"));
        Assert.Empty(provider.FindAll(".lightbox-error-state"));
    }

    [Fact]
    public async Task OnImageError_ShowsCleanErrorFallback_KeepsImgHiddenForRetry_AndRecoversOnLoad()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "missing.png",
                FilePath = "/spokesapi/files/chat/ch-1/missing.png?t=tok1",
                ContentType = "image/png"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        await provider.Find("img#lightbox-image").ErrorAsync();

        var imgAfterError = provider.Find("img#lightbox-image");
        Assert.Contains("lightbox-img-error", imgAfterError.ClassList);
        Assert.DoesNotContain("lightbox-img-loaded", imgAfterError.ClassList);
        Assert.DoesNotContain("lightbox-img-loading", imgAfterError.ClassList);
        Assert.Empty(provider.FindAll(".lightbox-spinner"));
        var errorState = provider.Find(".lightbox-error-state");
        Assert.Contains("Failed to load image.", errorState.TextContent);

        // If mediaLoader.retryBroken() subsequently succeeds after token recovery, onload clears the error state
        await provider.Find("img#lightbox-image").LoadAsync();

        var imgAfterRecovery = provider.Find("img#lightbox-image");
        Assert.Contains("lightbox-img-loaded", imgAfterRecovery.ClassList);
        Assert.DoesNotContain("lightbox-img-error", imgAfterRecovery.ClassList);
        Assert.Empty(provider.FindAll(".lightbox-error-state"));
    }

    [Fact]
    public async Task ChangeImage_ResetsLoadAndErrorStateForNextItem()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "first.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/first.jpg?t=tok1",
                ContentType = "image/jpeg"
            },
            new()
            {
                Id = "img-2",
                FileName = "second.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/second.jpg?t=tok2",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);
        await provider.Find("img#lightbox-image").ErrorAsync();
        Assert.Single(provider.FindAll(".lightbox-error-state"));

        var dialogComponent = provider.FindComponent<MediaViewerDialog>();
        await dialogComponent.InvokeAsync(() => dialogComponent.Instance.ChangeImage("left"));

        var img = provider.Find("img#lightbox-image");
        Assert.Equal("/spokesapi/files/albums/alb-1/second.jpg?t=tok2", img.GetAttribute("data-media-src"));
        Assert.Contains("lightbox-img-loading", img.ClassList);
        Assert.DoesNotContain("lightbox-img-error", img.ClassList);
        Assert.Single(provider.FindAll(".lightbox-spinner"));
        Assert.Empty(provider.FindAll(".lightbox-error-state"));
    }

    [Fact]
    public async Task EmptyFilePath_EntersErrorStateImmediatelyWithoutSpinning()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-empty",
                FileName = "empty.jpg",
                FilePath = "",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        var img = provider.Find("img#lightbox-image");
        Assert.Contains("lightbox-img-error", img.ClassList);
        Assert.DoesNotContain("lightbox-img-loading", img.ClassList);
        Assert.Empty(provider.FindAll(".lightbox-spinner"));
        Assert.Single(provider.FindAll(".lightbox-error-state"));
    }

    [Fact]
    public async Task ShareButton_InvokesOsShareSheetJs_WithoutOpeningInAppShareModal()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "vacation.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/vacation.jpg?t=tok1",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        var shareButton = provider.FindAll("button")
            .Single(b => b.TextContent.Contains("Share", StringComparison.Ordinal));
        await shareButton.ClickAsync();

        var shareInvocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "shareFileFromUrl");
        Assert.Equal(2, shareInvocation.Arguments.Count);
        Assert.Equal("vacation.jpg", shareInvocation.Arguments[0]);
        Assert.Equal("/spokesapi/files/albums/alb-1/vacation.jpg?t=tok1", shareInvocation.Arguments[1]);
        Assert.Empty(provider.FindComponents<ShareModal>());
        Assert.Single(provider.FindComponents<MediaViewerDialog>());
    }

    [Fact]
    public async Task ShareButton_AfterNavigatingToNextItem_SharesActiveMedia()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "first.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/first.jpg?t=tok1",
                ContentType = "image/jpeg"
            },
            new()
            {
                Id = "img-2",
                FileName = "second.mp4",
                FilePath = "/spokesapi/files/albums/alb-1/second.mp4?t=tok2",
                ContentType = "video/mp4"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);
        var dialogComponent = provider.FindComponent<MediaViewerDialog>();
        await dialogComponent.InvokeAsync(() => dialogComponent.Instance.ChangeImage("left"));

        var shareButton = provider.FindAll("button")
            .Single(b => b.TextContent.Contains("Share", StringComparison.Ordinal));
        await shareButton.ClickAsync();

        var shareInvocation = Assert.Single(JSInterop.Invocations, i => i.Identifier == "shareFileFromUrl");
        Assert.Equal("second.mp4", shareInvocation.Arguments[0]);
        Assert.Equal("/spokesapi/files/albums/alb-1/second.mp4?t=tok2", shareInvocation.Arguments[1]);
    }

    [Fact]
    public async Task ShareButton_WhenJsInteropFails_ShowsWarningSnackbar()
    {
        JSInterop.SetupVoid("shareFileFromUrl", _ => true)
            .SetException(new JSException("Share failed"));

        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-1",
                FileName = "broken.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/broken.jpg?t=tok1",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);
        var snackbar = Services.GetRequiredService<ISnackbar>();

        var shareButton = provider.FindAll("button")
            .Single(b => b.TextContent.Contains("Share", StringComparison.Ordinal));
        await shareButton.ClickAsync();

        var shown = Assert.Single(snackbar.ShownSnackbars);
        Assert.Equal(Severity.Warning, shown.Severity);
        Assert.Equal("Failed to share media.", shown.Message);
    }

    [Fact]
    public async Task EnableCaptions_ShowsCaptionPreview_InfoDrawerExif_AndInvokesSaveCallback()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        LightboxCaptionSaveRequest? savedRequest = null;
        Func<LightboxCaptionSaveRequest, Task<bool>> onSave = req =>
        {
            savedRequest = req;
            return Task.FromResult(true);
        };

        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-cap-1",
                FileName = "IMG_4829.JPG",
                FilePath = "/spokesapi/files/albums/alb-1/IMG_4829.JPG?t=tok1",
                ContentType = "image/jpeg",
                Title = "Pine Ridge",
                Caption = "Early morning hike",
                CanEditCaption = true,
                CameraSummary = "Northstar X100",
                ExposureSummary = "35mm · f/2.8 · 1/500s · ISO 200"
            }
        };

        var parameters = new DialogParameters
        {
            { nameof(MediaViewerDialog.MediaList), items },
            { nameof(MediaViewerDialog.InitialIndex), 0 },
            { nameof(MediaViewerDialog.EnableCaptions), true },
            { nameof(MediaViewerDialog.OpenInfoDrawerInitially), true },
            { nameof(MediaViewerDialog.OnSaveCaption), onSave }
        };

        await provider.InvokeAsync(() => dialogService.ShowAsync<MediaViewerDialog>("Media Lightbox", parameters));

        // Bottom caption preview and Info drawer EXIF pills render cleanly (with no confusing Next button)
        Assert.Contains("Pine Ridge", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("Early morning hike", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("Northstar X100", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("f/2.8", provider.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(provider.FindAll(".lightbox-info-drawer button"), b => b.TextContent.Trim() == "Next");

        // Typing 'f' or 'i' while focused in caption input must NOT trigger fullscreen or close the drawer
        var captionArea = provider.Find("textarea#lightbox-caption-input");
        await captionArea.TriggerEventAsync("onfocusin", new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
        var mudDialog = provider.FindComponent<MudDialog>();
        await mudDialog.InvokeAsync(() => mudDialog.Instance.OnKeyDown.InvokeAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "f" }));
        await mudDialog.InvokeAsync(() => mudDialog.Instance.OnKeyDown.InvokeAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "i" }));
        Assert.Single(provider.FindAll(".lightbox-info-drawer"));
        var dialogRoot = provider.Find(".album-media-dialog-container");
        Assert.DoesNotContain("100vw", dialogRoot.GetAttribute("style") ?? string.Empty, StringComparison.Ordinal);

        // Edit caption in drawer and click Save -> invokes OnSaveCaption and updates item in-place
        await captionArea.InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Updated trail story" });

        var saveBtn = provider.FindAll(".lightbox-info-drawer button")
            .First(b => b.TextContent.Trim() == "Save");
        await saveBtn.ClickAsync();

        Assert.NotNull(savedRequest);
        Assert.Equal("img-cap-1", savedRequest!.MediaId);
        Assert.Equal("Pine Ridge", savedRequest.Title);
        Assert.Equal("Updated trail story", savedRequest.Caption);
        Assert.Equal("Updated trail story", items[0].Caption);
    }

    [Fact]
    public async Task DisableCaptions_DefaultChatMode_OmitsCaptionAndInfoDrawerChrome()
    {
        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-chat-1",
                FileName = "chat-photo.jpg",
                FilePath = "/spokesapi/files/chat/ch-1/chat-photo.jpg?t=tok1",
                ContentType = "image/jpeg"
            }
        };

        var (provider, _) = await OpenMediaViewerAsync(items);

        Assert.Empty(provider.FindAll(".lightbox-info-drawer"));
        Assert.DoesNotContain("Add a caption...", provider.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClickingFooterCaptionAndDrawerHeader_TogglesInfoDrawerOpenAndClosed()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-toggle-1",
                FileName = "lake.jpg",
                FilePath = "/spokesapi/files/albums/alb-1/lake.jpg?t=tok1",
                ContentType = "image/jpeg",
                Title = "North Lake",
                Caption = "Sunset dock photo",
                CanEditCaption = true
            }
        };

        var parameters = new DialogParameters
        {
            { nameof(MediaViewerDialog.MediaList), items },
            { nameof(MediaViewerDialog.InitialIndex), 0 },
            { nameof(MediaViewerDialog.EnableCaptions), true },
            { nameof(MediaViewerDialog.OpenInfoDrawerInitially), false },
            { nameof(MediaViewerDialog.OnSaveCaption), (Func<LightboxCaptionSaveRequest, Task<bool>>)(_ => Task.FromResult(true)) }
        };

        await provider.InvokeAsync(() => dialogService.ShowAsync<MediaViewerDialog>("Media Lightbox", parameters));
        Assert.Empty(provider.FindAll(".lightbox-info-drawer"));
        Assert.DoesNotContain(".mud-dialog-actions {\n                display: none !important;", provider.Find("style").TextContent.Replace("\r\n", "\n"), StringComparison.Ordinal);

        // Clicking caption opens the Details panel and immediately hides the mobile actions bar without needing MudDialog re-mount
        await provider.Find(".lightbox-footer-caption-toggle").ClickAsync();
        Assert.Single(provider.FindAll(".lightbox-info-drawer"));
        Assert.Contains("@media (max-width: 959.98px)", provider.Find("style").TextContent, StringComparison.Ordinal);

        // Editing and clicking Save stays in non-fullscreen Details mode (never enters fullscreen)
        var captionArea = provider.Find("textarea#lightbox-caption-input");
        await captionArea.InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Saved dock memory" });
        var saveBtn = provider.FindAll(".lightbox-info-drawer button").First(b => b.TextContent.Trim() == "Save");
        await saveBtn.ClickAsync();
        Assert.Single(provider.FindAll(".lightbox-info-drawer"));
        Assert.Empty(provider.FindAll(".lightbox-fullscreen-exit-pill"));

        // Clicking caption again closes the Details panel and immediately restores the mobile actions bar
        await provider.Find(".lightbox-footer-caption-toggle").ClickAsync();
        Assert.Empty(provider.FindAll(".lightbox-info-drawer"));
        Assert.DoesNotContain("@media (max-width: 959.98px)", provider.Find("style").TextContent, StringComparison.Ordinal);

        // Re-open via caption and close via tapping the Details header toggle
        await provider.Find(".lightbox-footer-caption-toggle").ClickAsync();
        Assert.Single(provider.FindAll(".lightbox-info-drawer"));
        await provider.Find(".lightbox-drawer-header-toggle").ClickAsync();
        Assert.Empty(provider.FindAll(".lightbox-info-drawer"));
        Assert.DoesNotContain("@media (max-width: 959.98px)", provider.Find("style").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditableDrawerOpen_BlocksFullscreenShortcutEvenWithoutFocusIn_AndSingleTapClosesDrawerInsteadOfFullscreen()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var items = new List<LightboxMediaItem>
        {
            new()
            {
                Id = "img-mobile-1",
                FileName = "dogs.png",
                FilePath = "/spokesapi/files/albums/alb-1/dogs.png?t=tok1",
                ContentType = "image/jpeg",
                Title = "Two Dogs",
                Caption = "Buddy on the le",
                CanEditCaption = true
            }
        };

        var parameters = new DialogParameters
        {
            { nameof(MediaViewerDialog.MediaList), items },
            { nameof(MediaViewerDialog.InitialIndex), 0 },
            { nameof(MediaViewerDialog.EnableCaptions), true },
            { nameof(MediaViewerDialog.OpenInfoDrawerInitially), true },
            { nameof(MediaViewerDialog.OnSaveCaption), (Func<LightboxCaptionSaveRequest, Task<bool>>)(_ => Task.FromResult(true)) }
        };

        await provider.InvokeAsync(() => dialogService.ShowAsync<MediaViewerDialog>("Media Lightbox", parameters));
        Assert.Single(provider.FindAll(".lightbox-info-drawer"));

        // Simulate typing 'f' / 'F' / 'i' when mobile virtual keyboard did NOT fire focusin first
        var mudDialog = provider.FindComponent<MudDialog>();
        await mudDialog.InvokeAsync(() => mudDialog.Instance.OnKeyDown.InvokeAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "f" }));
        await mudDialog.InvokeAsync(() => mudDialog.Instance.OnKeyDown.InvokeAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "F" }));
        await mudDialog.InvokeAsync(() => mudDialog.Instance.OnKeyDown.InvokeAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "i" }));

        Assert.Single(provider.FindAll(".lightbox-info-drawer"));
        Assert.Empty(provider.FindAll(".lightbox-fullscreen-exit-pill"));

        // Single-tapping the photo while the edit panel is open dismisses the edit panel instead of entering fullscreen
        var viewer = provider.FindComponent<MediaViewerDialog>();
        await viewer.InvokeAsync(() => viewer.Instance.HandleImageSingleTapAsync());
        Assert.Empty(provider.FindAll(".lightbox-info-drawer"));
        Assert.Empty(provider.FindAll(".lightbox-fullscreen-exit-pill"));

        // Single-tapping the photo once the edit panel is closed enters fullscreen and shows touch-visible exit pill
        await viewer.InvokeAsync(() => viewer.Instance.HandleImageSingleTapAsync());
        Assert.Single(provider.FindAll(".lightbox-fullscreen-exit-pill"));

        // Browser fullscreenchange(false) syncs state back out of fullscreen so mobile is never trapped
        await viewer.InvokeAsync(() => viewer.Instance.OnBrowserFullscreenChanged(false));
        Assert.Empty(provider.FindAll(".lightbox-fullscreen-exit-pill"));
    }
}
