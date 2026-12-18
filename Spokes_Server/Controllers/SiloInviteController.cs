using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Silos;

namespace Spokes_Server.Controllers;

public static class SiloInviteCookieHelper
{
    public const string CookieName = "Spokes_Pending_Silo_Invite";
    private const string ProtectorPurpose = "Spokes.PendingSiloInvite.v1";

    public static void SetPendingInviteCookie(HttpContext context, IDataProtectionProvider dataProtection, string rawToken)
    {
        var protector = dataProtection.CreateProtector(ProtectorPurpose);
        var protectedValue = protector.Protect(rawToken);
        context.Response.Cookies.Append(CookieName, protectedValue, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = TimeSpan.FromMinutes(15),
            Path = "/"
        });
    }

    public static string? TryReadPendingInviteCookie(HttpContext context, IDataProtectionProvider dataProtection)
    {
        if (!context.Request.Cookies.TryGetValue(CookieName, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var protector = dataProtection.CreateProtector(ProtectorPurpose);
            return protector.Unprotect(raw);
        }
        catch
        {
            return null;
        }
    }

    public static void ClearPendingInviteCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
    }
}

[ApiController]
[AllowAnonymous]
public class SiloInviteController : ControllerBase
{
    private readonly ISiloJoinService _siloJoinService;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly UserService _userService;
    private readonly SystemConfigRepository? _systemConfigs;

    public SiloInviteController(
        ISiloJoinService siloJoinService,
        IDataProtectionProvider dataProtection,
        UserService userService,
        SystemConfigRepository? systemConfigs = null)
    {
        _siloJoinService = siloJoinService;
        _dataProtection = dataProtection;
        _userService = userService;
        _systemConfigs = systemConfigs;
    }

    [HttpPost("/join/{token}/request")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> RequestJoinAsync(string token, CancellationToken cancellationToken)
    {
        var configuredPublicUrl = _systemConfigs?.Get()?.ServerPublicUrl;
        if (!ServerUrlResolver.IsSameOriginRequest(HttpContext, configuredPublicUrl))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var validation = _siloJoinService.ValidateInviteToken(token);
        if (!validation.IsSuccess)
        {
            return Redirect($"/join/{Uri.EscapeDataString(token ?? string.Empty)}?status=invalid");
        }

        var employee = User?.Identity?.IsAuthenticated == true ? _userService.GetEmployee(User) : null;
        if (employee != null)
        {
            var result = await _siloJoinService.RedeemForEmployeeAsync(token, employee.Id, cancellationToken);
            if (!result.IsSuccess)
            {
                return Redirect($"/join/{Uri.EscapeDataString(token)}?status=error");
            }

            if (result.Value!.JoinedImmediately)
            {
                return Redirect("/chat");
            }

            return Redirect($"/join/{Uri.EscapeDataString(token)}?status=pending");
        }

        // Unauthenticated visitor: save invite token in signed HttpOnly cookie & forward back to unified /join/{token}
        SiloInviteCookieHelper.SetPendingInviteCookie(HttpContext, _dataProtection, token);
        return Redirect($"/join/{Uri.EscapeDataString(token)}");
    }
}
