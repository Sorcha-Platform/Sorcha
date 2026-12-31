// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Sorcha.Cryptography.Configuration;
using Sorcha.Cryptography.SdJwt;

namespace Sorcha.Cryptography.Extensions;

/// <summary>
/// Extension methods for registering cryptography services in the DI container.
/// </summary>
public static class CryptographyServiceExtensions
{
    /// <summary>
    /// Adds SD-JWT VC services to the service collection.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSdJwtServices(this IServiceCollection services)
    {
        services.AddSingleton<ISdJwtService, SdJwtService>();
        services.AddSingleton<ISdJwtSigner, SdJwtSigner>();
        return services;
    }

    /// <summary>
    /// Binds <see cref="CryptographyDefaultsOptions"/> from the <c>Cryptography</c> section and
    /// validates it against the algorithm registry at host startup (SEC-016). Register it in every
    /// service that chooses an algorithm for a new key.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddCryptographyDefaults(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<CryptographyDefaultsOptions>()
            .Bind(configuration.GetSection(CryptographyDefaultsOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<CryptographyDefaultsOptions>, CryptographyDefaultsValidator>());
        return services;
    }
}
