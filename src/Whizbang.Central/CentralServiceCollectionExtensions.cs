// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Offloads;
using Whizbang.Core.OperatingMode;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>Registers the central service.</summary>
/// <docs>fundamentals/security/central-service#hosting-shapes</docs>
/// <tests>tests/Whizbang.Central.Component.Tests/CentralEndpointsTests.cs</tests>
public static class CentralServiceCollectionExtensions {
  /// <summary>
  /// Makes this service the deployment's central service (#2852): binds <see cref="WhizbangCentralOptions"/> from
  /// <c>Whizbang:Central</c>, then applies <paramref name="configure"/>; keeps keys in the separate key database
  /// (<c>AddWhizbangSubjectKeyDatabase</c>, configured from <c>Whizbang:DataProtection:KeyDatabase</c> and
  /// <paramref name="keyDatabase"/>), which is also this service's own <see cref="ISubjectKeyStore"/>, in process; and
  /// registers the token issuer, the enrollment directory (<see cref="ICentralEnrollment"/>) and the metrics. Map the
  /// endpoints with <c>MapWhizbangCentral()</c>.
  /// </summary>
  /// <remarks>
  /// It composes into a dedicated host or into an application service, which then holds the role beside its own work. A
  /// service holding the role registers no central-service client: registering both fails here, whichever comes first. The
  /// central tables live in the key database, never in the hosting service's own; the key database's own-database refusal
  /// still applies. A second call adds nothing.
  /// </remarks>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Sets the central service's options in code; wins over configuration.</param>
  /// <param name="keyDatabase">Sets the key database's options in code; wins over configuration.</param>
  /// <returns>The service collection.</returns>
  /// <exception cref="InvalidOperationException">The service also registers a central-service client.</exception>
  public static IServiceCollection AddWhizbangCentral(this IServiceCollection services, Action<WhizbangCentralOptions>? configure = null,
      Action<SubjectKeyDatabaseOptions>? keyDatabase = null) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Any(static d => d.ServiceType == typeof(CentralClientRegistration))) {
      throw new InvalidOperationException(CentralClientRegistration.CONFLICT);
    }
    if (services.Any(static d => d.ServiceType == typeof(CentralServiceRole))) {
      return services;
    }
    services.AddSingleton(CentralServiceRole.Instance);
    // Logging is the framework's, as AddWhizbang and TryAddWhizbangDefaults register it: TryAdd-based, so a host's own
    // logging is untouched and a bare service collection still logs.
    services.AddLogging();
    services.AddWhizbangSubjectKeyDatabase(keyDatabase);
    services.AddSingleton(sp => {
      var options = WhizbangCentralOptions.Read(sp.GetService<IConfiguration>());
      configure?.Invoke(options);
      return options;
    });
    services.AddHttpClient(CentralTrustedIssuers.HTTP_CLIENT).AsWhizbangInfrastructure();
    services.TryAddSingleton(static sp => new PostgresCentralDirectory(
      sp.GetRequiredService<SubjectKeyDatabaseOptions>(), sp.GetRequiredService<PostgresSubjectKeyStore>(),
      sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton<ICentralDirectory>(static sp => sp.GetRequiredService<PostgresCentralDirectory>());
    services.TryAddSingleton<ICentralEnrollment>(static sp => sp.GetRequiredService<ICentralDirectory>());
    services.TryAddSingleton(static sp => new CentralSigningKeys(
      sp.GetRequiredService<ICentralDirectory>(), KeyWrapperOf(sp.GetRequiredService<SubjectKeyDatabaseOptions>()),
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton(static sp => new CentralTrustedIssuers(
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetRequiredService<IHttpClientFactory>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton(static sp => new CentralTokenService(
      sp.GetRequiredService<ICentralDirectory>(), sp.GetRequiredService<CentralSigningKeys>(), sp.GetRequiredService<CentralTrustedIssuers>(),
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton<ICentralKeyDestroyer>(static sp => new PostgresCentralKeyDestroyer(
      sp.GetRequiredService<PostgresSubjectKeyStore>(), sp.GetRequiredService<ISubjectKeyCache>()));
    services.TryAddSingleton<ICentralKeyBackend>(static sp => new KeyStoreCentralBackend(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ICentralKeyDestroyer>()));
    services.TryAddSingleton(static sp => new CentralMetrics(sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
    services.TryAddSingleton(static sp => new CentralServer {
      Directory = sp.GetRequiredService<ICentralDirectory>(),
      Tokens = sp.GetRequiredService<CentralTokenService>(),
      SigningKeys = sp.GetRequiredService<CentralSigningKeys>(),
      Store = sp.GetRequiredService<ISubjectKeyStore>(),
      Destroyer = sp.GetRequiredService<ICentralKeyDestroyer>(),
      Backend = sp.GetRequiredService<ICentralKeyBackend>(),
      Metrics = sp.GetRequiredService<CentralMetrics>(),
      OperatingState = sp.GetRequiredService<IOperatingState>(),
      Logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Whizbang.Central"),
    });
    return services;
  }

  /// <summary>The key database's key encryption key, which wraps the signing keys as it wraps every data key.</summary>
  internal static IMessageBodyKeyWrapper KeyWrapperOf(SubjectKeyDatabaseOptions options) =>
    options.KeyWrapper ?? (string.IsNullOrWhiteSpace(options.KeyEncryptionKey?.Reveal())
      ? throw new InvalidOperationException(
        $"The central service has no key encryption key: set {SubjectKeyDatabaseOptions.SECTION}:KeyEncryptionKey (32 bytes in "
        + "base64, from a secret store) or a KeyWrapper. Its signing keys are never stored unwrapped.")
      : new LocalAesKeyWrapper(options.KeyEncryptionKeyId, Convert.FromBase64String(options.KeyEncryptionKey.Reveal())));
}
