using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Resources;

namespace Spokes_Server.Components.Dialogs.Communication.Chat;

/// <summary>
/// Shared UI helper for posting an active Event Album share link as a rich
/// <c>#[Title](eventalbum:{ShareId})</c> chat card directly to a chosen channel.
/// Used by both <see cref="AlbumExternalShareDialog"/> and <c>Albums.razor</c>.
/// </summary>
public static class EventAlbumChatPostHelper
{
    public static async Task<bool> PostEventLinkToChatAsync(
        ExternalShareLink link,
        Album album,
        Employee currentUser,
        IDialogService dialogService,
        IChatService chatService,
        Database db,
        ScopedKeystoreService scopedKeystore,
        ISnackbar snackbar,
        NavigationManager nav,
        IStringLocalizer<AppResources> loc)
    {
        var settings = link.GetSettings<AlbumShareSettings>();
        var parameters = new DialogParameters<ShareModal>
        {
            { x => x.DialogTitle, loc["Post Event Album to Chat"].Value },
            { x => x.ConfirmButtonText, loc["Post to Chat"].Value },
            { x => x.ShowOptionalNote, true },
            { x => x.OptionalNotePlaceholder, loc["e.g. Drop your favorite photos from the event here!"].Value },
            { x => x.PreviewTitle, string.IsNullOrWhiteSpace(album.Title) ? loc["Event Album"].Value : album.Title },
            { x => x.PreviewSubtitle, settings.IsPublished ? loc["Published Gallery — members can browse and download"].Value : loc["Event Photo Drop — members upload without a passcode"].Value }
        };

        var options = new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseButton = true };
        var dialog = await dialogService.ShowAsync<ShareModal>(loc["Post Event Album to Chat"].Value, parameters, options);
        var result = await dialog.Result;
        if (result == null || result.Canceled || result.Data is not ShareModal.ShareResult shareResult || string.IsNullOrWhiteSpace(shareResult.ChannelId))
        {
            return false;
        }

        var targetChannel = db.ChatChannels.GetById(shareResult.ChannelId);
        if (targetChannel == null)
        {
            snackbar.Add(loc["Selected channel is no longer available."].Value, Severity.Error);
            return false;
        }

        if (targetChannel.IsEncrypted && !scopedKeystore.IsUnlocked)
        {
            var unlockDialog = await dialogService.ShowAsync<UnlockVaultDialog>(
                loc["Unlock Vault"].Value,
                new DialogParameters { ["Employee"] = currentUser },
                new DialogOptions { MaxWidth = MaxWidth.ExtraSmall, FullWidth = true });
            var unlockRes = await unlockDialog.Result;
            if (unlockRes == null || unlockRes.Canceled || !scopedKeystore.IsUnlocked)
            {
                return false;
            }
        }

        var tag = ChatEntityTagHelper.FormatTag("eventalbum", link.Id, album.Title);
        var messageContent = string.IsNullOrWhiteSpace(shareResult.OptionalNote)
            ? tag
            : $"{shareResult.OptionalNote}\n{tag}";

        var sendRes = await chatService.SendMessageAsync(new SendMessageOptions
        {
            ChannelId = targetChannel.Id,
            SenderId = currentUser.Id,
            Content = messageContent,
            PrivateKey = scopedKeystore.GetPrivateKey()
        });

        if (!sendRes.IsSuccess)
        {
            snackbar.Add(sendRes.ErrorMessage ?? loc["Unable to post event album to chat."].Value, Severity.Error);
            return false;
        }

        var channelId = targetChannel.Id;
        snackbar.Add(
            loc["Event album posted to chat!"].Value,
            Severity.Success,
            cfg =>
            {
                cfg.Action = loc["Open Channel"].Value;
                cfg.ActionColor = Color.Primary;
                cfg.OnClick = _ =>
                {
                    nav.NavigateTo($"/chat/{Uri.EscapeDataString(channelId)}");
                    return Task.CompletedTask;
                };
            });

        return true;
    }
}
