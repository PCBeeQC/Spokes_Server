using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Tests.TestHelpers;

public static class TestIdentityServiceExtensions
{
    public static IServiceCollection AddTestSessionService(this IServiceCollection services, bool asSingleton = false)
    {
        services.AddOptions();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.TryAddSingleton<IOpenIdConfigurationProvider, OpenIdConfigurationProvider>();
        services.TryAddSingleton<GlobalKeystoreService>();
        services.TryAddSingleton<FileTokenService>();
        services.TryAddSingleton<ISlideshowSessionService, SlideshowSessionService>();
        if (asSingleton)
            services.AddSingleton<SessionService>();
        else
            services.AddScoped<SessionService>();
        return services;
    }

    public static IServiceCollection AddTestUserService(this IServiceCollection services)
    {
        services.AddScoped<UserService>(sp => new UserService(
            sp.GetRequiredService<AuthenticationStateProvider>(),
            sp.GetRequiredService<HrContext>(),
            sp.GetRequiredService<CoreContext>(),
            sp.GetService<SessionService>()));
        return services;
    }
}
