using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Components.Pages.Admin.ModerationTabs;
using Spokes_Server.Components.Pages.Chat;
using Spokes_Server.Components.UI;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Tests.TestHelpers;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Chat;

public class ChatSidebarTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly ChatNotificationService _chatNotifications;
    private readonly Employee _alex;
    private readonly Employee _sophie;
    private readonly Employee _sam;

    public ChatSidebarTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_ChatSidebarTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddMemoryCache();
        Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        Services.AddHttpContextAccessor();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataPath"] = _testDataDir,
            ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
        }).Build();

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSpokesConfiguration(config);
        Services.AddSpokesDatabase();
        Services.AddSpokesCoreServices();

        const string currentUserId = "emp-alex";
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, currentUserId),
                new Claim("EmployeeId", currentUserId),
                new Claim("SessionId", "sess-alex-1")
            ],
            authenticationType: "TestAuth");
        var authState = new AuthenticationState(new ClaimsPrincipal(identity));
        var mockAuthProvider = new Mock<AuthenticationStateProvider>();
        mockAuthProvider.Setup(p => p.GetAuthenticationStateAsync()).ReturnsAsync(authState);

        Services.AddSingleton<AuthenticationStateProvider>(mockAuthProvider.Object);
        Services.AddTestSessionService(asSingleton: true);
        Services.AddTestUserService();

        _db = Services.GetRequiredService<Database>();
        _db.ChatCategories.EnsureDefaultCategories();
        _chatNotifications = Services.GetRequiredService<ChatNotificationService>();

        _alex = new Employee
        {
            Id = currentUserId,
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _sophie = new Employee
        {
            Id = "emp-sophie",
            FirstName = "Sophie",
            LastName = "Martin",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _sam = new Employee
        {
            Id = "emp-sam",
            FirstName = "Sam",
            LastName = "Taylor",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };

        _db.Employees.Save(_alex);
        _db.Employees.Save(_sophie);
        _db.Employees.Save(_sam);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, recursive: true); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    [Fact]
    public async Task Render_VisibleCategoriesAndChannels_UsesBlockWrappersAndOmitsInvisibleCategories()
    {
        var baseTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var general = CreatePublicChannel("ch-general", "General", displayOrder: 0, lastActivity: baseTime);
        var voiceLounge = CreatePublicChannel("ch-voice", "Voice Lounge", displayOrder: 1, lastActivity: baseTime, isVoice: true);
        var dmSophie = CreateDirectChannel("dm-sophie", _alex.Id, _sophie.Id, baseTime.AddMinutes(5));
        var dmSam = CreateDirectChannel("dm-sam", _alex.Id, _sam.Id, baseTime.AddMinutes(1));

        var channels = new List<ChatChannel> { general, voiceLounge, dmSophie, dmSam };
        string? selectedId = null;

        var cut = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, channels)
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        var categoryWrappers = cut.FindAll("div[data-cat]");
        var renderedCategoryIds = categoryWrappers.Select(el => el.GetAttribute("data-cat")).ToList();

        Assert.Contains(ChatSidebarCategoryResolver.PublicCategoryId, renderedCategoryIds);
        Assert.Contains(ChatSidebarCategoryResolver.DirectCategoryId, renderedCategoryIds);
        Assert.DoesNotContain(ChatSidebarCategoryResolver.TeamsCategoryId, renderedCategoryIds);
        Assert.DoesNotContain(ChatSidebarCategoryResolver.ArchiveCategoryId, renderedCategoryIds);

        // Regression guard for iOS WebKit disappearing rows: category wrappers must be normal block divs, never display: contents.
        Assert.All(categoryWrappers, wrapper =>
        {
            var inlineStyle = wrapper.GetAttribute("style") ?? string.Empty;
            Assert.DoesNotContain("contents", inlineStyle, StringComparison.OrdinalIgnoreCase);
        });

        var publicRows = cut.FindAll("div[data-cat='sys_public'] div[role='button']");
        Assert.Equal(2, publicRows.Count);
        Assert.Contains("General", publicRows[0].TextContent);
        Assert.Contains("Voice Lounge", publicRows[1].TextContent);

        var directRows = cut.FindAll("div[data-cat='sys_direct'] div[role='button']");
        Assert.Equal(2, directRows.Count);
        Assert.Contains("Sophie Martin", directRows[0].TextContent);
        Assert.Contains("Sam Taylor", directRows[1].TextContent);

        await cut.InvokeAsync(() => publicRows[0].Click());
        Assert.Equal(general.Id, selectedId);
    }

    [Fact]
    public async Task DirectMessageRecencyReorderAndUnreadUpdate_PreservesAllChannelsAndReflectsNewOrder()
    {
        var baseTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var general = CreatePublicChannel("ch-general", "General", displayOrder: 0, lastActivity: baseTime);
        var dmSophie = CreateDirectChannel("dm-sophie", _alex.Id, _sophie.Id, baseTime.AddMinutes(10));
        var dmSam = CreateDirectChannel("dm-sam", _alex.Id, _sam.Id, baseTime.AddMinutes(2));

        var channels = new List<ChatChannel> { general, dmSophie, dmSam };
        string? selectedId = null;

        var cut = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, channels)
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        var initialDirectRows = cut.FindAll("div[data-cat='sys_direct'] div[role='button']");
        Assert.Equal(2, initialDirectRows.Count);
        Assert.Contains("Sophie Martin", initialDirectRows[0].TextContent);
        Assert.Contains("Sam Taylor", initialDirectRows[1].TextContent);

        // Simulate incoming message from Sam while user was away: newer activity + persisted message preview + unread badge
        var newerTimestamp = baseTime.AddMinutes(30);
        dmSam.LastActivityAt = newerTimestamp;
        _db.ChatChannels.Save(dmSam);
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-sam-1",
            ChannelId = dmSam.Id,
            SenderId = _sam.Id,
            Content = "Hey Alex, quick update!",
            SentAt = newerTimestamp
        });
        await _chatNotifications.InitializeAsync(_alex.Id);

        cut.Render(parameters => parameters
            .Add(p => p.Channels, [general, dmSophie, dmSam])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        var updatedDirectRows = cut.FindAll("div[data-cat='sys_direct'] div[role='button']");
        Assert.Equal(2, updatedDirectRows.Count);
        Assert.Contains("Sam Taylor", updatedDirectRows[0].TextContent);
        Assert.Contains("Hey Alex, quick update!", updatedDirectRows[0].TextContent);
        Assert.Contains("Sophie Martin", updatedDirectRows[1].TextContent);

        Assert.Single(cut.FindAll("div[data-cat='sys_public'] div[role='button']"));

        await cut.InvokeAsync(() => updatedDirectRows[0].Click());
        Assert.Equal(dmSam.Id, selectedId);
    }

    [Fact]
    public async Task MobileHideAndReturnCycle_WithChannelUpdatesWhileHidden_RendersCompleteUpdatedList()
    {
        var baseTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var general = CreatePublicChannel("ch-general", "General", displayOrder: 0, lastActivity: baseTime);
        var dmSophie = CreateDirectChannel("dm-sophie", _alex.Id, _sophie.Id, baseTime.AddMinutes(5));
        string? selectedId = null;

        var cut = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, [general, dmSophie])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.IsMobile, true)
            .Add(p => p.SelectedChannelId, (string?)null)
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        Assert.Single(cut.FindAll("div[data-cat='sys_public'] div[role='button']"));
        Assert.Single(cut.FindAll("div[data-cat='sys_direct'] div[role='button']"));

        // Navigate into a channel on mobile (sidebar suppressed while hidden)
        cut.Render(parameters => parameters
            .Add(p => p.Channels, [general, dmSophie])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.IsMobile, true)
            .Add(p => p.SelectedChannelId, general.Id)
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        // While hidden, a new channel and a newer DM arrive
        var announcements = CreatePublicChannel("ch-news", "Announcements", displayOrder: 1, lastActivity: baseTime.AddMinutes(15));
        var dmSam = CreateDirectChannel("dm-sam", _alex.Id, _sam.Id, baseTime.AddMinutes(20));

        // Return to the mobile sidebar (SelectedChannelId -> null)
        cut.Render(parameters => parameters
            .Add(p => p.Channels, [general, announcements, dmSophie, dmSam])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam])
            .Add(p => p.IsMobile, true)
            .Add(p => p.SelectedChannelId, (string?)null)
            .Add(p => p.OnChannelSelected, EventCallback.Factory.Create<string>(this, id => selectedId = id)));

        var publicRows = cut.FindAll("div[data-cat='sys_public'] div[role='button']");
        Assert.Equal(2, publicRows.Count);
        Assert.Contains("General", publicRows[0].TextContent);
        Assert.Contains("Announcements", publicRows[1].TextContent);

        var directRows = cut.FindAll("div[data-cat='sys_direct'] div[role='button']");
        Assert.Equal(2, directRows.Count);
        Assert.Contains("Sam Taylor", directRows[0].TextContent);
        Assert.Contains("Sophie Martin", directRows[1].TextContent);

        await cut.InvokeAsync(() => directRows[0].Click());
        Assert.Equal(dmSam.Id, selectedId);
    }

    [Fact]
    public async Task SiloChannelsTab_CategoryHeaderAddButton_OpensCreateChannelDialogWithInitialCategoryId()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var chatService = Services.GetRequiredService<IChatService>();

        _alex.IsAdmin = true;
        _db.Employees.Save(_alex);

        siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = siloService.GetDefaultSilo();
        var catRes = chatService.CreateCategory("Family Planning", _alex.Id, defaultSilo.Id);
        Assert.True(catRes.IsSuccess);
        var customCat = catRes.Value!;

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var cut = Render<SiloChannelsTab>(parameters => parameters
            .Add(p => p.CurrentUser, _alex)
            .Add(p => p.TargetSilo, defaultSilo)
            .Add(p => p.SearchQuery, string.Empty));

        var addButtons = cut.FindAll("button[title='Add channel to category']");
        Assert.True(addButtons.Count >= 2);

        // Clicking '+' on the custom category header must open CreateChannelDialog with InitialCategoryId (no InvalidOperationException)
        var ex = await Record.ExceptionAsync(() => cut.InvokeAsync(() => addButtons[^1].Click()));
        Assert.Null(ex);

        var dialog = dialogProvider.FindComponent<CreateChannelDialog>();
        Assert.Equal(customCat.Id, dialog.Instance.InitialCategoryId);
    }

    [Fact]
    public async Task ManageCategoriesDialog_LockSiloScope_HidesSiloSelectorGlobalCategoriesAndPreservesGlobalOrder()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var chatService = Services.GetRequiredService<IChatService>();

        _alex.IsAdmin = true;
        _db.Employees.Save(_alex);

        siloService.EnsureDefaultSiloAndMigrate();
        var secondSiloRes = await siloService.CreateSiloAsync(
            new CreateSiloRequest(
                Name: "Cabin Crew",
                Description: "Weekend trips",
                Icon: Icons.Material.Filled.Cabin,
                Color: "#2196F3",
                MemberIds: [_alex.Id],
                ManagerIds: [_alex.Id],
                CreateDefaultChannel: false),
            _alex.Id);
        Assert.True(secondSiloRes.IsSuccess);
        var secondSilo = secondSiloRes.Value!;
        Assert.Equal(2, siloService.GetUserSilos(_alex.Id).Count);

        var cat1 = chatService.CreateCategory("Planning", _alex.Id, secondSilo.Id);
        var cat2 = chatService.CreateCategory("Recipes", _alex.Id, secondSilo.Id);
        Assert.True(cat1.IsSuccess && cat2.IsSuccess);

        var dmBefore = _db.ChatCategories.GetById(ChatSidebarCategoryResolver.DirectCategoryId)!.DisplayOrder;

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        await dialogProvider.InvokeAsync(async () =>
        {
            await dialogService.ShowAsync<ManageCategoriesDialog>("Manage Categories", new DialogParameters
            {
                [nameof(ManageCategoriesDialog.CurrentUserId)] = _alex.Id,
                [nameof(ManageCategoriesDialog.InitialSiloId)] = secondSilo.Id,
                [nameof(ManageCategoriesDialog.LockSiloScope)] = true
            });
        });

        var dlg = dialogProvider.FindComponent<ManageCategoriesDialog>();
        var bodyText = dlg.Markup;
        var fullDialogMarkup = dialogProvider.Markup;

        // No Silo dropdown selector when locked to a specific silo
        Assert.Empty(dlg.FindComponents<MudSelect<string>>());
        // Header (rendered by MudDialogProvider) includes the locked silo chip; body omits per-row silo chips and global system categories
        Assert.Contains("Cabin Crew", fullDialogMarkup);
        Assert.DoesNotContain("Cabin Crew", bodyText);
        Assert.Contains("Planning", bodyText);
        Assert.Contains("Recipes", bodyText);
        Assert.DoesNotContain("DIRECT MESSAGES", bodyText);
        Assert.DoesNotContain("GROUP CHATS", bodyText);
        Assert.DoesNotContain("Archived", bodyText);

        // Moving the last silo category up must persist while leaving global DIRECT MESSAGES DisplayOrder intact
        var enabledUpButtons = dlg.FindComponents<MudIconButton>()
            .Where(b => b.Instance.Icon == Icons.Material.Filled.KeyboardArrowUp && !b.Instance.Disabled)
            .ToList();
        Assert.NotEmpty(enabledUpButtons);

        await dlg.InvokeAsync(() => enabledUpButtons[^1].Find("button").Click());

        var reloadedCat1 = _db.ChatCategories.GetById(cat1.Value!.Id)!;
        var reloadedCat2 = _db.ChatCategories.GetById(cat2.Value!.Id)!;
        var dmAfter = _db.ChatCategories.GetById(ChatSidebarCategoryResolver.DirectCategoryId)!.DisplayOrder;

        Assert.True(reloadedCat2.DisplayOrder < reloadedCat1.DisplayOrder);
        Assert.Equal(dmBefore, dmAfter);
    }

    [Fact]
    public async Task ChatComposer_MobileFabMenu_PagesAndClosesImmediatelyAfterPhotoAction()
    {
        _alex.IsAdmin = true;
        _db.Employees.Save(_alex);

        Render<MudPopoverProvider>();
        var cut = Render<ChatComposer>(parameters => parameters
            .Add(p => p.IsMobile, true)
            .Add(p => p.CanPost, true)
            .Add(p => p.ChannelId, "ch-mobile-fab")
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie]));

        var fabMenu = cut.FindComponent<MudFabMenu>();
        Assert.False(fabMenu.Instance.GetState(x => x.Open));

        // Open FAB menu via its main trigger button
        await cut.InvokeAsync(() => fabMenu.Find("button.mud-fab-menu-button").Click());
        Assert.True(fabMenu.Instance.GetState(x => x.Open));

        // Switch to page 2 ("More") and verify menu stays open on page 1
        var moreItem = cut.FindComponents<MudFabMenuItem>().Single(i => i.Instance.Label == "More");
        await cut.InvokeAsync(() => moreItem.Find("button").Click());
        Assert.True(fabMenu.Instance.GetState(x => x.Open));
        Assert.Equal("1", cut.Find(".chat-mobile-fab-wrap").GetAttribute("data-fab-page"));

        // Switch back to page 1 ("Back")
        var backItem = cut.FindComponents<MudFabMenuItem>().Single(i => i.Instance.Label == "Back");
        await cut.InvokeAsync(() => backItem.Find("button").Click());
        Assert.True(fabMenu.Instance.GetState(x => x.Open));
        Assert.Equal("0", cut.Find(".chat-mobile-fab-wrap").GetAttribute("data-fab-page"));

        // Trigger "Photo" — FAB menu must close immediately (ShouldRender fingerprint must track _mobileFabOpen)
        var photoItem = cut.FindComponents<MudFabMenuItem>().Single(i => i.Instance.Label == "Photo");
        await cut.InvokeAsync(() => photoItem.Find("button").Click());
        Assert.False(fabMenu.Instance.GetState(x => x.Open));
    }

    [Fact]
    public async Task SiloFilter_KeepsDirectBotAndGroupChatsVisible_AndCountsOnlyHiddenSiloUnreadsOnAllPill()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        _alex.IsAdmin = true;
        _db.Employees.Save(_alex);

        siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = siloService.GetDefaultSilo();
        var secondSiloRes = await siloService.CreateSiloAsync(
            new CreateSiloRequest(
                Name: "Cabin Crew",
                Description: "Weekend trips",
                Icon: Icons.Material.Filled.Cabin,
                Color: "#2196F3",
                MemberIds: [_alex.Id],
                ManagerIds: [_alex.Id],
                CreateDefaultChannel: false),
            _alex.Id);
        Assert.True(secondSiloRes.IsSuccess);
        var secondSilo = secondSiloRes.Value!;
        Assert.Equal(2, siloService.GetUserSilos(_alex.Id).Count);
        // Only Alex is in secondSilo; Sophie and Sam are NOT members of secondSilo.

        var baseTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var defaultGeneral = CreatePublicChannel("ch-default-gen", "Main Hall", displayOrder: 0, lastActivity: baseTime);
        defaultGeneral.SiloId = defaultSilo.Id;
        _db.ChatChannels.Save(defaultGeneral);

        var secondGeneral = CreatePublicChannel("ch-cabin-gen", "Cabin Lounge", displayOrder: 0, lastActivity: baseTime);
        secondGeneral.SiloId = secondSilo.Id;
        _db.ChatChannels.Save(secondGeneral);

        var dmSophie = CreateDirectChannel("dm-sophie-cross", _alex.Id, _sophie.Id, baseTime.AddMinutes(5));
        var dmBot = new ChatChannel
        {
            Id = "dm-bot-helper",
            Name = "Helper Bot",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = [_alex.Id, "bot:helper-1"],
            LastActivityAt = baseTime.AddMinutes(4)
        };
        _db.ChatChannels.Save(dmBot);

        var groupChat = new ChatChannel
        {
            Id = "grp-weekend",
            Name = "Weekend Planning",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = [_alex.Id, _sophie.Id, _sam.Id],
            LastActivityAt = baseTime.AddMinutes(3)
        };
        _db.ChatChannels.Save(groupChat);

        // Seed 1 unread in dmSophie (always visible) and 2 unreads in defaultGeneral (hidden when filtering to Cabin Crew)
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-dm-unread-1",
            ChannelId = dmSophie.Id,
            SenderId = _sophie.Id,
            Content = "Cross-silo hello",
            SentAt = baseTime.AddMinutes(10)
        });
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-gen-unread-1",
            ChannelId = defaultGeneral.Id,
            SenderId = _sophie.Id,
            Content = "Main hall update 1",
            SentAt = baseTime.AddMinutes(11)
        });
        _db.ChatMessages.Save(new ChatMessage
        {
            Id = "msg-gen-unread-2",
            ChannelId = defaultGeneral.Id,
            SenderId = _sam.Id,
            Content = "Main hall update 2",
            SentAt = baseTime.AddMinutes(12)
        });
        await _chatNotifications.InitializeAsync(_alex.Id);

        var channels = new List<ChatChannel> { defaultGeneral, secondGeneral, dmSophie, dmBot, groupChat };
        var cut = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, channels)
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam]));

        // Select "Cabin Crew" silo pill
        var cabinPill = cut.FindAll("button.spokes-silo-pill").Single(b => b.TextContent.Contains("Cabin Crew"));
        await cut.InvokeAsync(() => cabinPill.Click());

        // Workspace channels are filtered: Cabin Lounge visible, Main Hall hidden
        Assert.Contains("Cabin Lounge", cut.Markup);
        Assert.DoesNotContain("Main Hall", cut.Markup);

        // Direct Messages (including cross-silo Sophie and Bot DM) and Group Chats stay visible
        var directRows = cut.FindAll("div[data-cat='sys_direct'] div[role='button']");
        Assert.Equal(2, directRows.Count);
        Assert.Contains("Sophie Martin", cut.Find("div[data-cat='sys_direct']").TextContent);

        var groupRows = cut.FindAll("div[data-cat='sys_groups'] div[role='button']");
        Assert.Single(groupRows);
        Assert.Contains("Weekend Planning", groupRows[0].TextContent);

        // "All" pill badge counts only the 2 hidden Main Hall unreads (not the already-visible DM unread)
        var allPill = cut.FindAll("button.spokes-silo-pill").First();
        var allBadge = allPill.QuerySelector(".spokes-silo-pill-unread");
        Assert.NotNull(allBadge);
        Assert.Equal("2", allBadge!.TextContent.Trim());
    }

    [Fact]
    public async Task SiloRow_ZeroSilosShowsMutedNoSilosPill_OneSiloShowsSingleSiloPill_AndRequestButtonFollowsPermission()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        _sophie.IsAdmin = true;
        _db.Employees.Save(_sophie);
        siloService.EnsureDefaultSiloAndMigrate();
        var defaultSilo = siloService.GetDefaultSilo();

        // Remove Alex from default silo so Alex has 0 silos and NO Silos.Request permission
        Assert.True(siloService.RemoveMember(defaultSilo.Id, _alex.Id, _sophie.Id).IsSuccess);
        Assert.Empty(siloService.GetUserSilos(_alex.Id));

        var cutZeroNoPerm = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, [])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie]));

        // Auto-hide search grabber pill remains present
        Assert.NotNull(cutZeroNoPerm.Find(".chat-sidebar-search-pull-hint"));
        // Muted "No silos" static pill shown, no '+' request button
        var mutedPill = cutZeroNoPerm.Find(".chat-silo-filter-bar .spokes-silo-pill.is-muted.is-static");
        Assert.Contains("No silos", mutedPill.TextContent);
        Assert.Empty(cutZeroNoPerm.FindAll(".chat-silo-add-btn"));

        // Grant Silos.Request -> '+' button appears next to "No silos" pill
        _alex.Permissions.Add(AppPermissions.Silos.Request);
        _db.Employees.Save(_alex);
        var cutZeroWithPerm = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, [])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie]));

        Assert.NotNull(cutZeroWithPerm.Find(".chat-silo-filter-bar .spokes-silo-pill.is-muted.is-static"));
        Assert.Single(cutZeroWithPerm.FindAll(".chat-silo-add-btn"));

        // Add Alex to 1 silo -> displays that silo's active static pill (no "All" pill) + '+' button
        Assert.True(siloService.AddMember(defaultSilo.Id, _alex.Id, _sophie.Id).IsSuccess);
        var cutOneSilo = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, [])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie]));

        var singlePill = cutOneSilo.Find(".chat-silo-filter-bar .spokes-silo-pill.is-active.is-static");
        Assert.Contains(defaultSilo.Name, singlePill.TextContent);
        Assert.DoesNotContain("No silos", cutOneSilo.Find(".chat-silo-filter-bar").TextContent);
        Assert.DoesNotContain("All", cutOneSilo.Find(".chat-silo-filter-bar").TextContent);
        Assert.Single(cutOneSilo.FindAll(".chat-silo-add-btn"));
        Assert.Single(cutOneSilo.FindAll(".chat-silo-action-btn"));
    }

    [Fact]
    public async Task SiloRowReorderButton_ReplacesSearchSortMenu_AndRespectsPersonalSiloDmGroupOrder()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        var chatService = Services.GetRequiredService<IChatService>();
        _sophie.IsAdmin = true;
        _db.Employees.Save(_sophie);
        siloService.EnsureDefaultSiloAndMigrate();
        var siloDefault = siloService.GetDefaultSilo();

        var siloGaming = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            MemberIds: [_alex.Id, _sophie.Id]), _sophie.Id)).Value!;

        var now = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        var defaultChan = CreatePublicChannel("ch-fam-1", "family-chat", 0, now);
        defaultChan.SiloId = siloDefault.Id;
        _db.ChatChannels.Save(defaultChan);

        var gamingChan = CreatePublicChannel("ch-gam-1", "gaming-chat", 0, now);
        gamingChan.SiloId = siloGaming.Id;
        _db.ChatChannels.Save(gamingChan);

        var groupChan = new ChatChannel
        {
            Id = "ch-grp-1",
            Name = "Weekend Crew",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = [_alex.Id, _sophie.Id, _sam.Id],
            DisplayOrder = 0,
            LastActivityAt = now
        };
        _db.ChatChannels.Save(groupChan);
        var dmChan = CreateDirectChannel("ch-dm-1", _alex.Id, _sophie.Id, now);

        // Save personal order: Direct Messages -> Gaming -> Group Chats -> Default Silo
        var saveRes = chatService.SavePersonalSidebarOrder(
            _alex.Id,
            customSiloOrder: new Dictionary<string, int>
            {
                [siloGaming.Id] = 0,
                [siloDefault.Id] = 1
            },
            customCategoryOrder: new Dictionary<string, int>
            {
                ["sys_direct"] = 0,
                [siloGaming.DefaultCategoryId] = 1,
                ["sys_groups"] = 2,
                [siloDefault.DefaultCategoryId] = 3
            });
        Assert.True(saveRes.IsSuccess);

        var cut = Render<ChatSidebar>(parameters => parameters
            .Add(p => p.Channels, [defaultChan, gamingChan, groupChan, dmChan])
            .Add(p => p.CurrentUserId, _alex.Id)
            .Add(p => p.Employees, [_alex, _sophie, _sam]));

        // Old sort LazyMudMenu is removed from the search row; reorder action button lives in the silo row
        Assert.Empty(cut.FindAll(".chat-sidebar-search-inner .mud-menu"));
        Assert.Single(cut.FindAll(".chat-silo-filter-bar .chat-silo-action-btn"));

        // Silo pills honor personal silo order (All -> Gaming -> Default)
        var pillLabels = cut.FindAll(".chat-silo-filter-bar .spokes-silo-pill-label")
            .Select(e => e.TextContent.Trim())
            .ToList();
        Assert.Equal(["All", "Gaming", siloDefault.Name], pillLabels);

        // Channel list categories honor personal section order (DM -> Gaming -> Groups -> Default)
        var catOrder = cut.FindAll(".chat-sidebar-channel-list > div[data-cat]")
            .Select(e => e.GetAttribute("data-cat"))
            .ToList();
        Assert.Equal(["sys_direct", siloGaming.DefaultCategoryId, "sys_groups", siloDefault.DefaultCategoryId], catOrder);
    }

    [Fact]
    public async Task SidebarReorderDialog_ToggleBetweenSilosAndFull_ReordersTextAndVoiceSeparatelyAndSavesAtomically()
    {
        var siloService = Services.GetRequiredService<ISiloService>();
        _sophie.IsAdmin = true;
        _db.Employees.Save(_sophie);
        siloService.EnsureDefaultSiloAndMigrate();
        var siloDefault = siloService.GetDefaultSilo();
        var siloGaming = (await siloService.CreateSiloAsync(new CreateSiloRequest(
            Name: "Gaming",
            MemberIds: [_alex.Id, _sophie.Id]), _sophie.Id)).Value!;

        var now = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        var text1 = CreatePublicChannel("ch-t1", "alpha", 0, now, isVoice: false);
        text1.SiloId = siloDefault.Id;
        var text2 = CreatePublicChannel("ch-t2", "beta", 1, now, isVoice: false);
        text2.SiloId = siloDefault.Id;
        var voice1 = CreatePublicChannel("ch-v1", "lounge-1", 0, now, isVoice: true);
        voice1.SiloId = siloDefault.Id;
        var voice2 = CreatePublicChannel("ch-v2", "lounge-2", 1, now, isVoice: true);
        voice2.SiloId = siloDefault.Id;
        var gamChan = CreatePublicChannel("ch-g1", "lobby", 0, now, isVoice: false);
        gamChan.SiloId = siloGaming.Id;
        _db.ChatChannels.Save(text1);
        _db.ChatChannels.Save(text2);
        _db.ChatChannels.Save(voice1);
        _db.ChatChannels.Save(voice2);
        _db.ChatChannels.Save(gamChan);

        var dialogProvider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var parameters = new DialogParameters
        {
            [nameof(SidebarReorderDialog.CurrentUserId)] = _alex.Id,
            [nameof(SidebarReorderDialog.Channels)] = new List<ChatChannel> { text1, text2, voice1, voice2, gamChan },
            [nameof(SidebarReorderDialog.Employees)] = new List<Employee> { _alex, _sophie },
            [nameof(SidebarReorderDialog.IncludeProjects)] = false,
            [nameof(SidebarReorderDialog.IncludeTeams)] = false
        };

        var dialogRef = await dialogProvider.InvokeAsync(() =>
            dialogService.ShowAsync<SidebarReorderDialog>("Sidebar Order", parameters));
        dialogProvider.Render();

        // Switch from Silos -> Channels & Categories mode via MudToggleGroup
        var fullToggleBtn = dialogProvider.FindAll(".sidebar-reorder-mode-toggle button")
            .First(b => b.TextContent.Contains("Channels & Categories", StringComparison.OrdinalIgnoreCase));
        await dialogProvider.InvokeAsync(() => fullToggleBtn.Click());

        // Verify text2's Down button is disabled (does NOT dead-swap with voice1!)
        var text2Row = dialogProvider.Find("[data-reorder-chan='ch-t2']");
        var text2DownBtn = text2Row.QuerySelector("button[title='Move down']");
        Assert.NotNull(text2DownBtn);
        Assert.True(text2DownBtn!.HasAttribute("disabled"));

        // Move text2 above text1, and voice2 above voice1
        var text2UpBtn = text2Row.QuerySelector("button[title='Move up']")!;
        await dialogProvider.InvokeAsync(() => text2UpBtn.Click());

        var voice2UpBtn = dialogProvider.Find("[data-reorder-chan='ch-v2'] button[title='Move up']");
        await dialogProvider.InvokeAsync(() => voice2UpBtn.Click());

        // Switch back to Silos view and move Gaming above Default -> preserves our channel draft!
        var silosToggleBtn = dialogProvider.FindAll(".sidebar-reorder-mode-toggle button")
            .First(b => b.TextContent.Contains("Silos", StringComparison.OrdinalIgnoreCase));
        await dialogProvider.InvokeAsync(() => silosToggleBtn.Click());

        var gamingUpBtn = dialogProvider.FindAll(".mud-dialog .mud-list-item")
            .First(li => li.TextContent.Contains("Gaming", StringComparison.Ordinal))
            .QuerySelector("button[title='Move up']")!;
        await dialogProvider.InvokeAsync(() => gamingUpBtn.Click());

        // Click Save -> commits Silos + Categories + Channels atomically
        var saveBtn = dialogProvider.FindAll(".mud-dialog-actions button")
            .First(b => b.TextContent.Trim().Equals("Save", StringComparison.OrdinalIgnoreCase));
        await dialogProvider.InvokeAsync(() => saveBtn.Click());

        var res = await dialogRef.Result;
        Assert.NotNull(res);
        Assert.False(res!.Canceled);

        var updatedAlex = _db.Employees.GetById(_alex.Id)!;
        Assert.True(updatedAlex.UsesCustomSidebarOrder);
        Assert.True(updatedAlex.CustomSiloOrder[siloGaming.Id] < updatedAlex.CustomSiloOrder[siloDefault.Id]);
        Assert.True(updatedAlex.CustomChannelOrder[text2.Id] < updatedAlex.CustomChannelOrder[text1.Id]);
        Assert.True(updatedAlex.CustomChannelOrder[voice2.Id] < updatedAlex.CustomChannelOrder[voice1.Id]);
    }

    private ChatChannel CreatePublicChannel(string id, string name, int displayOrder, DateTime lastActivity, bool isVoice = false)
    {
        var channel = new ChatChannel
        {
            Id = id,
            Name = name,
            ChannelType = ChatChannelType.General,
            DisplayOrder = displayOrder,
            LastActivityAt = lastActivity,
            IsVoiceChannel = isVoice
        };
        _db.ChatChannels.Save(channel);
        return channel;
    }

    private ChatChannel CreateDirectChannel(string id, string userA, string userB, DateTime lastActivity)
    {
        var channel = new ChatChannel
        {
            Id = id,
            Name = id,
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = [userA, userB],
            LastActivityAt = lastActivity
        };
        _db.ChatChannels.Save(channel);
        return channel;
    }
}
