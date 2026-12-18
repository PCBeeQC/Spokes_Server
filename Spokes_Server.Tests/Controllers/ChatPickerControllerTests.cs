using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;

namespace Spokes_Server.Tests.Controllers;

public class ChatPickerControllerTests : TestDataTestBase
{
    private const string MemberId = "member-sophie";
    private const string NoChatMemberId = "member-nochat";
    private const string BannedMemberId = "member-banned";
    private const string InactiveMemberId = "member-inactive";

    private readonly DiskPersistenceService _persistence;
    private readonly EmployeeRepository _employees;
    private readonly ChatStateService _chatState;
    private readonly ChatPickerPreferencesService _preferences;
    private readonly Mock<IGifSearchService> _gifSearch = new();

    public ChatPickerControllerTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "DataPath", _testDataPath },
            { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
        }).Build();
        _persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        _employees = new EmployeeRepository(_persistence, config);
        _employees.Save(new Employee { Id = MemberId, FirstName = "Sophie", LastName = "Martin", Permissions = [AppPermissions.Chat.Use] });
        _employees.Save(new Employee { Id = NoChatMemberId, FirstName = "Alex", LastName = "Tremblay", Permissions = [] });
        _employees.Save(new Employee { Id = BannedMemberId, FirstName = "Sam", LastName = "Bouchard", IsBanned = true, Permissions = [AppPermissions.Chat.Use] });
        _employees.Save(new Employee { Id = InactiveMemberId, FirstName = "Pat", LastName = "Gagnon", IsActive = false, Permissions = [AppPermissions.Chat.Use] });
        _chatState = new ChatStateService();
        _preferences = new ChatPickerPreferencesService(_employees, _chatState);
    }

    public override void Dispose()
    {
        _persistence.Dispose();
        base.Dispose();
    }

    private ChatPickerController CreateController(string? employeeId = MemberId)
    {
        var identity = employeeId == null
            ? new ClaimsIdentity()
            : new ClaimsIdentity([new Claim("EmployeeId", employeeId)], "Cookies");
        return new ChatPickerController(_preferences, _gifSearch.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    // --- Authorization: logged-in members only -------------------------------------------------

    private async Task<bool> IsAuthorizedForEndpointAsync(MethodInfo action, ClaimsPrincipal principal)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(options =>
        {
            // Mirrors the production fail-closed DefaultPolicy in AuthenticationExtensions.
            options.DefaultPolicy = new AuthorizationPolicyBuilder("Smart")
                .RequireAuthenticatedUser()
                .RequireClaim("EmployeeId")
                .Build();
            options.AddPolicy(AppPermissions.Chat.Use, policy => policy.Requirements.Add(new PermissionRequirement(AppPermissions.Chat.Use)));
        });
        services.AddSingleton<IAuthorizationHandler>(new PermissionAuthorizationHandler(_employees));
        await using var sp = services.BuildServiceProvider();

        var authorizeData = typeof(ChatPickerController).GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Cast<IAuthorizeData>()
            .ToList();
        var policy = await AuthorizationPolicy.CombineAsync(sp.GetRequiredService<IAuthorizationPolicyProvider>(), authorizeData);
        Assert.NotNull(policy);

        var result = await sp.GetRequiredService<IAuthorizationService>().AuthorizeAsync(principal, resource: null, policy!);
        return result.Succeeded;
    }

    public static IEnumerable<object[]> PickerActions() =>
        typeof(ChatPickerController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Any())
            .Select(m => new object[] { m.Name });

    [Theory]
    [MemberData(nameof(PickerActions))]
    public async Task EveryPickerEndpoint_RequiresLoggedInMemberWithChatPermission(string actionName)
    {
        var action = typeof(ChatPickerController).GetMethod(actionName)!;

        // No endpoint (GIF search included) may opt out of authentication.
        Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        Assert.Empty(typeof(ChatPickerController).GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var externalShareGuest = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("ExternalShareSessionId", "guest-session-1")], ExternalShareAuthConstants.SchemeName));
        var memberWithoutChat = new ClaimsPrincipal(new ClaimsIdentity([new Claim("EmployeeId", NoChatMemberId)], "Cookies"));
        var bannedMember = new ClaimsPrincipal(new ClaimsIdentity([new Claim("EmployeeId", BannedMemberId)], "Cookies"));
        var inactiveMember = new ClaimsPrincipal(new ClaimsIdentity([new Claim("EmployeeId", InactiveMemberId)], "Cookies"));
        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim("EmployeeId", MemberId)], "Cookies"));

        Assert.False(await IsAuthorizedForEndpointAsync(action, anonymous));
        Assert.False(await IsAuthorizedForEndpointAsync(action, externalShareGuest));
        Assert.False(await IsAuthorizedForEndpointAsync(action, memberWithoutChat));
        Assert.False(await IsAuthorizedForEndpointAsync(action, bannedMember));
        Assert.False(await IsAuthorizedForEndpointAsync(action, inactiveMember));
        Assert.True(await IsAuthorizedForEndpointAsync(action, member));
    }

    // --- Behaviour ------------------------------------------------------------------------------

    [Fact]
    public void RecordEmoji_ThenGetRecents_ReturnsPersistedRecents()
    {
        var controller = CreateController();

        Assert.IsType<OkObjectResult>(controller.RecordEmoji(new ChatPickerRecentEmojiRequest("🎉")));
        Assert.IsType<OkObjectResult>(controller.RecordGif(new ChatPickerRecentGifRequest("https://media.example.test/party.gif")));

        var ok = Assert.IsType<OkObjectResult>(controller.GetRecents());
        var dto = Assert.IsType<ChatPickerRecentsDto>(ok.Value);
        Assert.Equal(new[] { "🎉" }, dto.Emojis);
        Assert.Equal(new[] { "https://media.example.test/party.gif" }, dto.Gifs);
    }

    [Fact]
    public void RecordEmoji_WithInvalidValue_ReturnsBadRequestAndDoesNotPersist()
    {
        var controller = CreateController();

        Assert.IsType<BadRequestObjectResult>(controller.RecordEmoji(new ChatPickerRecentEmojiRequest("<script>")));
        Assert.Empty(_employees.GetById(MemberId)!.RecentEmojis);
    }

    [Fact]
    public void Endpoints_WithoutEmployeeClaim_ReturnUnauthorized()
    {
        var controller = CreateController(employeeId: null);

        Assert.IsType<UnauthorizedObjectResult>(controller.GetRecents());
        Assert.IsType<UnauthorizedObjectResult>(controller.RecordEmoji(new ChatPickerRecentEmojiRequest("😀")));
    }

    [Fact]
    public async Task SearchGifs_RejectsOverlongQueryWithoutCallingProvider()
    {
        var controller = CreateController();

        var result = await controller.SearchGifs(new string('a', ChatPickerController.MaxGifQueryLength + 1));

        Assert.IsType<BadRequestObjectResult>(result);
        _gifSearch.Verify(s => s.SearchGifsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SearchGifs_WhenProviderNotConfigured_ReturnsErrorEnvelope()
    {
        _gifSearch.Setup(s => s.SearchGifsAsync("cats", 0, null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GifSearchResult { HasMore = false, ErrorMessage = "GIF provider not configured." });
        var controller = CreateController();

        var result = await controller.SearchGifs("cats");

        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status502BadGateway, error.StatusCode);
        Assert.True(string.IsNullOrEmpty(controller.Response.Headers.CacheControl.ToString()));
    }

    [Fact]
    public async Task SearchGifs_MapsProviderResultsAndPaging()
    {
        _gifSearch.Setup(s => s.SearchGifsAsync("cats", 20, "cursor-2", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GifSearchResult
            {
                Results = [new GifItem { Url = "https://media.example.test/cat.gif", PreviewUrl = "https://media.example.test/cat-small.gif", AspectRatio = 1.5 }],
                HasMore = true,
                NextCursor = "cursor-3",
                NewOffset = 40
            });
        var controller = CreateController();

        var result = await controller.SearchGifs("  cats  ", offset: 20, cursor: "cursor-2", append: true);

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ChatPickerGifSearchResponse>(ok.Value);
        var item = Assert.Single(response.Results);
        Assert.Equal("https://media.example.test/cat.gif", item.Url);
        Assert.Equal(1.5, item.AspectRatio);
        Assert.True(response.HasMore);
        Assert.Equal("cursor-3", response.NextCursor);
        Assert.Equal(40, response.NextOffset);
        Assert.Equal("private, max-age=300", controller.Response.Headers.CacheControl.ToString());
    }
}
