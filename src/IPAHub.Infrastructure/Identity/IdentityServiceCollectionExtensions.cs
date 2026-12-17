using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Infrastructure.Identity;

public static class IdentityServiceCollectionExtensions
{
    /// <summary>Users, API keys, password hashing, TOTP and login. Data Protection must be configured by the host.</summary>
    public static IServiceCollection AddIpaHubIdentity(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IUserStore, UserStore>();
        services.AddSingleton<IApiKeyStore, ApiKeyStore>();
        services.AddSingleton(_ => new PasswordService());
        services.AddSingleton<TotpSecretProtector>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton<ILoginClientAddress, HttpLoginClientAddress>();
        services.AddSingleton<LoginService>();
        return services;
    }
}
