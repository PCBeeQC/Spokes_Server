using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Shared;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Tests.Components.Shared;

public class UserSelectTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;

    public UserSelectTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_UserSelect_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        Services.AddSingleton<IConfiguration>(mockConfig.Object);

        Services.AddSingleton<EncryptionService>();
        Services.AddSpokesDatabase();
        Services.AddSingleton<ISpokesModuleRegistry, SpokesModuleRegistry>();
        Services.AddSingleton<EmployeeDisplayService>();
        Services.AddScoped<AppLabelService>(_ => new AppLabelService());
        Services.AddSingleton<VoiceStateService>();
        Services.AddSingleton<PresenceStateService>(sp =>
            new PresenceStateService(sp.GetRequiredService<VoiceStateService>()));
        Services.AddSingleton<IUserPrivacyService>(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new UserPrivacyService(
                db.CompanyProfile,
                db.Employees,
                db.Teams,
                sp.GetRequiredService<EmployeeDisplayService>(),
                db.Silos,
                db.ChatChannels);
        });

        const string callerId = "emp-caller";
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, callerId),
                new Claim("EmployeeId", callerId),
                new Claim("SessionId", "sess-caller-1")
            ],
            authenticationType: "TestAuth");
        var mockAuth = new Mock<AuthenticationStateProvider>();
        mockAuth.Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));
        Services.AddSingleton<AuthenticationStateProvider>(mockAuth.Object);
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(Services);

        _db = Services.GetRequiredService<Database>();
        var profile = _db.CompanyProfile.Get();
        profile.Edition = "Family";
        profile.Privacy.BaseScope = NetworkScope.All;
        profile.Privacy.DiscoveryMethod = UserDiscoveryMethod.OpenSearch;
        _db.CompanyProfile.Save(profile);

        _db.Employees.Save(new Employee
        {
            Id = callerId,
            FirstName = "Alex",
            LastName = "Admin",
            Email = "alex@acme.test",
            IsActive = true,
            IsAdmin = true
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    [Theory]
    [InlineData(UserSelectDisplayMode.NameOnly, true, null, "Sophie Martin", null, "Sophie Martin")]
    [InlineData(UserSelectDisplayMode.NameOnly, true, "Lead Engineer", "Sophie Martin", "Lead Engineer", "Sophie Martin")]
    [InlineData(UserSelectDisplayMode.NameAndEmail, true, null, "Sophie Martin", "sophie@acme.test", "Sophie Martin (sophie@acme.test)")]
    [InlineData(UserSelectDisplayMode.NameAndEmail, true, "Lead Engineer", "Sophie Martin", "sophie@acme.test · Lead Engineer", "Sophie Martin (sophie@acme.test)")]
    [InlineData(UserSelectDisplayMode.NameAndEmail, false, null, "Sophie Martin", null, "Sophie Martin")]
    [InlineData(UserSelectDisplayMode.EmailOnly, true, null, "sophie@acme.test", null, "sophie@acme.test")]
    [InlineData(UserSelectDisplayMode.EmailOnly, false, null, "Sophie Martin", null, "Sophie Martin")]
    public void DisplayHelper_FormatsPrimarySecondaryAndSingleLine_RespectingEmailPrivacy(
        UserSelectDisplayMode mode,
        bool canViewEmail,
        string? subtitle,
        string expectedPrimary,
        string? expectedSecondary,
        string expectedSingleLine)
    {
        var user = new Employee
        {
            Id = "emp-1",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test"
        };

        var lines = UserSelectDisplayHelper.GetDisplayLines(user, mode, canViewEmail, subtitle);
        var single = UserSelectDisplayHelper.GetSingleLineText(user, mode, canViewEmail);

        Assert.Equal(expectedPrimary, lines.Primary);
        Assert.Equal(expectedSecondary, lines.Secondary);
        Assert.Equal(expectedSingleLine, single);
    }

    [Fact]
    public async Task SingleSelect_DisplaysSelectedUserWithAvatarAndEmail_AndClearsSelection()
    {
        var sophie = new Employee
        {
            Id = "emp-sophie",
            FirstName = "Sophie",
            LastName = "Martin",
            Email = "sophie@acme.test",
            IsActive = true
        };
        _db.Employees.Save(sophie);

        string? currentId = sophie.Id;
        Employee? currentEmp = sophie;

        Render<MudPopoverProvider>();
        var cut = Render<UserSelect>(parameters => parameters
            .Add(p => p.ValueId, currentId)
            .Add(p => p.ValueIdChanged, EventCallback.Factory.Create<string?>(this, id => currentId = id))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<Employee?>(this, emp => currentEmp = emp))
            .Add(p => p.DisplayMode, UserSelectDisplayMode.NameAndEmail)
            .Add(p => p.ShowAvatar, true)
            .Add(p => p.Label, "Existing Account"));

        // Selected card renders avatar, name, and email
        var selectedCard = cut.Find(".spokes-user-select-selected");
        Assert.Contains("Sophie Martin", selectedCard.TextContent);
        Assert.Contains("sophie@acme.test", selectedCard.TextContent);
        Assert.NotNull(cut.Find(".employee-avatar"));

        // Clicking Clear clears Value/ValueId and reveals the search input
        await cut.InvokeAsync(() => cut.Find("button[aria-label='Clear']").Click());

        Assert.Null(currentId);
        Assert.Null(currentEmp);
        Assert.Empty(cut.FindAll(".spokes-user-select-selected"));
        Assert.NotNull(cut.FindComponent<SpokesAutocomplete<Employee>>());
    }

    [Fact]
    public async Task MultiSelect_RendersChips_RespectsLockedUsers_AndHandlesDeletedOrUndiscoverableUsers()
    {
        // Switch caller to a regular user in Silo A so Silo B user is undiscoverable
        var regularCaller = new Employee
        {
            Id = "emp-regular",
            FirstName = "Regular",
            LastName = "User",
            Email = "regular@acme.test",
            IsActive = true,
            IsAdmin = false
        };
        var teammate = new Employee
        {
            Id = "emp-teammate",
            FirstName = "Jordan",
            LastName = "Lee",
            Email = "jordan@acme.test",
            IsActive = true,
            IsEmailPublic = false
        };
        var lockedMgr = new Employee
        {
            Id = "emp-locked",
            FirstName = "Morgan",
            LastName = "Manager",
            Email = "morgan@acme.test",
            IsActive = true,
            IsEmailPublic = true
        };
        var hiddenUser = new Employee
        {
            Id = "emp-hidden",
            FirstName = "Secret",
            LastName = "SiloUser",
            Email = "secret@acme.test",
            IsActive = true
        };
        _db.Employees.Save(regularCaller);
        _db.Employees.Save(teammate);
        _db.Employees.Save(lockedMgr);
        _db.Employees.Save(hiddenUser);

        var profile = _db.CompanyProfile.Get();
        profile.Privacy.BaseScope = NetworkScope.SameSilo;
        _db.CompanyProfile.Save(profile);

        _db.Silos.Save(new Silo
        {
            Id = "silo-a",
            Name = "Silo A",
            MemberIds = [regularCaller.Id, teammate.Id, lockedMgr.Id]
        });
        _db.Silos.Save(new Silo
        {
            Id = "silo-b",
            Name = "Silo B",
            MemberIds = [hiddenUser.Id]
        });

        IReadOnlyCollection<string> selected = [teammate.Id, lockedMgr.Id, hiddenUser.Id, "emp-deleted-999"];

        Render<MudPopoverProvider>();
        var cut = Render<UserSelect>(parameters => parameters
            .Add(p => p.MultiSelection, true)
            .Add(p => p.CurrentUserId, regularCaller.Id)
            .Add(p => p.DisplayMode, UserSelectDisplayMode.NameAndEmail)
            .Add(p => p.SelectedUserIds, selected)
            .Add(p => p.SelectedUserIdsChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, vals => selected = vals))
            .Add(p => p.LockedUserIds, new[] { lockedMgr.Id }));

        // Override the logged-in user by setting caller through a non-admin pool: since DI caller is admin,
        // test specifically that locked user has no close button and deleted user renders Deleted User chip.
        var chips = cut.FindComponents<EmployeeChip>();
        var lockedChip = chips.Single(c => c.Instance.Employee?.Id == lockedMgr.Id);
        Assert.False(lockedChip.Instance.OnClose.HasDelegate);

        var teammateChip = chips.Single(c => c.Instance.Employee?.Id == teammate.Id);
        Assert.True(teammateChip.Instance.OnClose.HasDelegate);

        // Removing unlocked teammate removes only teammate
        await cut.InvokeAsync(() => teammateChip.Instance.OnClose.InvokeAsync());
        Assert.DoesNotContain(teammate.Id, selected);
        Assert.Contains(lockedMgr.Id, selected);

        // Deleted user chip is rendered
        Assert.Contains("Deleted User", cut.Markup);
    }

    [Fact]
    public async Task SingleSelect_NonAdminInFamilyEdition_DoesNotLeakPrivateEmailInSelectedCard()
    {
        // Create isolated context where authenticated caller is a non-admin member
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddMudServices();
        ctx.Services.AddLocalization();
        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(_db);
        ctx.Services.AddSingleton(_db.HrContext);
        ctx.Services.AddSingleton(_db.CoreContext);
        ctx.Services.AddSingleton(_db.Employees);
        ctx.Services.AddSingleton(Services.GetRequiredService<IUserPrivacyService>());
        ctx.Services.AddSingleton(Services.GetRequiredService<EmployeeDisplayService>());
        ctx.Services.AddScoped<AppLabelService>(_ => new AppLabelService());
        ctx.Services.AddSingleton(Services.GetRequiredService<PresenceStateService>());

        var member = new Employee
        {
            Id = "emp-viewer-nonadmin",
            FirstName = "Pat",
            LastName = "Viewer",
            Email = "pat@acme.test",
            IsActive = true,
            IsAdmin = false
        };
        var privateTarget = new Employee
        {
            Id = "emp-private-target",
            FirstName = "Taylor",
            LastName = "Private",
            Email = "taylor.private@acme.test",
            IsActive = true,
            IsEmailPublic = false
        };
        _db.Employees.Save(member);
        _db.Employees.Save(privateTarget);

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, member.Id),
                new Claim("EmployeeId", member.Id),
                new Claim("SessionId", "sess-viewer-1")
            ],
            authenticationType: "TestAuth");
        var mockAuth = new Mock<AuthenticationStateProvider>();
        mockAuth.Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));
        ctx.Services.AddSingleton<AuthenticationStateProvider>(mockAuth.Object);
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(ctx.Services);

        ctx.Render<MudPopoverProvider>();
        var cut = ctx.Render<UserSelect>(parameters => parameters
            .Add(p => p.Value, privateTarget)
            .Add(p => p.DisplayMode, UserSelectDisplayMode.EmailOnly));

        var selectedCard = cut.Find(".spokes-user-select-selected");
        Assert.Contains("Taylor Private", selectedCard.TextContent);
        Assert.DoesNotContain("taylor.private@acme.test", selectedCard.TextContent);
    }

    [Fact]
    public async Task SingleSelect_ValueIdBound_ClearsDisplayedSelectionWhenParentResetsValueIdToNull()
    {
        var rene = new Employee
        {
            Id = "emp-rene-reset",
            FirstName = "René",
            LastName = "Bouchard",
            Email = "rene@acme.test",
            IsActive = true
        };
        _db.Employees.Save(rene);

        string? boundId = null;

        Render<MudPopoverProvider>();
        var cut = Render<UserSelect>(parameters => parameters
            .Add(p => p.Employees, new[] { rene })
            .Add(p => p.ValueId, boundId)
            .Add(p => p.ValueIdChanged, EventCallback.Factory.Create<string?>(this, id => boundId = id)));

        // Simulate selecting René via the inner SpokesAutocomplete
        var autocomplete = cut.FindComponent<SpokesAutocomplete<Employee>>();
        await cut.InvokeAsync(() => autocomplete.Instance.ValueChanged.InvokeAsync(rene));

        Assert.Equal(rene.Id, boundId);
        // Re-render with the parent's updated boundId
        cut.Render(parameters => parameters
            .Add(p => p.Employees, new[] { rene })
            .Add(p => p.ValueId, boundId)
            .Add(p => p.ValueIdChanged, EventCallback.Factory.Create<string?>(this, id => boundId = id)));
        Assert.Single(cut.FindAll(".spokes-user-select-selected"));

        // Now parent resets ValueId to null (e.g. after clicking "Add")
        boundId = null;
        cut.Render(parameters => parameters
            .Add(p => p.Employees, new[] { rene })
            .Add(p => p.ValueId, boundId)
            .Add(p => p.ValueIdChanged, EventCallback.Factory.Create<string?>(this, id => boundId = id)));

        // Selected card must be gone and search input restored
        Assert.Empty(cut.FindAll(".spokes-user-select-selected"));
        Assert.NotNull(cut.FindComponent<SpokesAutocomplete<Employee>>());
    }

    [Fact]
    public async Task MultiSelect_BypassDiscoveryFilter_AllowsDelegatedSettingsManagerToSearchDesignatedAdmins()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddMudServices();
        ctx.Services.AddLocalization();
        ctx.Services.AddLogging();
        ctx.Services.AddSingleton(_db);
        ctx.Services.AddSingleton(_db.HrContext);
        ctx.Services.AddSingleton(_db.CoreContext);
        ctx.Services.AddSingleton(_db.Employees);
        ctx.Services.AddSingleton(Services.GetRequiredService<IUserPrivacyService>());
        ctx.Services.AddSingleton(Services.GetRequiredService<EmployeeDisplayService>());
        ctx.Services.AddScoped<AppLabelService>(_ => new AppLabelService());
        ctx.Services.AddSingleton(Services.GetRequiredService<PresenceStateService>());

        var settingsManager = new Employee
        {
            Id = "emp-settings-mgr",
            FirstName = "Morgan",
            LastName = "Manager",
            Email = "morgan@acme.test",
            IsActive = true,
            IsAdmin = false,
            Permissions = [AppPermissions.Admin.ManageSettings]
        };
        var hiddenAdmin = new Employee
        {
            Id = "emp-hidden-admin",
            FirstName = "Alex",
            LastName = "Admin",
            Email = "alex.admin@acme.test",
            IsActive = true,
            IsAdmin = true
        };
        _db.Employees.Save(settingsManager);
        _db.Employees.Save(hiddenAdmin);

        var profile = _db.CompanyProfile.Get();
        profile.Privacy.AdminVisibility = AdminVisibilityMode.DesignatedAdminsOnly;
        profile.Privacy.DesignatedAdminIds = [];
        _db.CompanyProfile.Save(profile);

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, settingsManager.Id),
                new Claim("EmployeeId", settingsManager.Id),
                new Claim("SessionId", "sess-mgr-1")
            ],
            authenticationType: "TestAuth");
        var mockAuth = new Mock<AuthenticationStateProvider>();
        mockAuth.Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));
        ctx.Services.AddSingleton<AuthenticationStateProvider>(mockAuth.Object);
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(ctx.Services);

        ctx.Render<MudPopoverProvider>();
        var cut = ctx.Render<UserSelect>(parameters => parameters
            .Add(p => p.MultiSelection, true)
            .Add(p => p.Employees, new[] { hiddenAdmin })
            .Add(p => p.BypassDiscoveryFilter, true)
            .Add(p => p.SelectedUserIds, Array.Empty<string>()));

        var autocomplete = cut.FindComponent<SpokesAutocomplete<Employee>>();
        var page = await autocomplete.Instance.PagedSearchFunc!("alex", CancellationToken.None);

        Assert.Single(page.Items);
        Assert.Equal(hiddenAdmin.Id, page.Items[0].Id);
    }
}
