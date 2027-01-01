// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Transports;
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
  /// registers the token issuer, the enrollment directory (<see cref="ICentralEnrollment"/>) and the metrics. With a
  /// transport registered, every destroy that commits is announced on the broker (#3066), and the role's instances receive
  /// the announcements like any service. Map the endpoints with <c>MapWhizbangCentral()</c>.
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
    // #3065: the key encryption key comes from the configured key backends (the key database's own, a registered vault),
    // so the key database is built over the central service's choice of it, as are its signing keys.
    services.TryAddSingleton<ICentralVaultKeyCatalog>(static sp => new PostgresCentralVaultKeys(
      sp.GetRequiredService<SubjectKeyDatabaseOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton(static sp => {
      var vault = sp.GetService<ICentralKeyVault>();
      return new CentralKeyProtection(sp.GetRequiredService<SubjectKeyDatabaseOptions>(), sp.GetRequiredService<WhizbangCentralOptions>(),
        vault, vault is null ? null : sp.GetRequiredService<ICentralVaultKeyCatalog>(), sp.GetService<TimeProvider>() ?? TimeProvider.System);
    });
    services.Replace(ServiceDescriptor.Singleton(static sp => {
      var options = sp.GetRequiredService<SubjectKeyDatabaseOptions>();
      var protection = sp.GetRequiredService<CentralKeyProtection>();
      var built = new SubjectKeyDatabaseOptions {
        ConnectionString = options.ConnectionString,
        Schema = options.Schema,
        KeyEncryptionKeyId = options.KeyEncryptionKeyId,
        KeyWrapper = protection.Wrapper,
        PseudonymizeSubjects = options.PseudonymizeSubjects,
        SubjectPepper = options.SubjectPepper,
        SubjectPepperId = options.SubjectPepperId,
        PepperSource = options.PepperSource ?? protection.PepperSource,
      };
      foreach (var retired in options.RetiredSubjectPeppers) {
        built.RetiredSubjectPeppers.Add(retired);
      }
      return SubjectKeyDatabaseServiceCollectionExtensions.Metered(new PostgresSubjectKeyStore(built, sp.GetService<TimeProvider>()), sp);
    }));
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
      sp.GetRequiredService<ICentralDirectory>(), sp.GetRequiredService<CentralKeyProtection>().Wrapper,
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton(static sp => new CentralTrustedIssuers(
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetRequiredService<IHttpClientFactory>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton(static sp => new CentralTokenService(
      sp.GetRequiredService<ICentralDirectory>(), sp.GetRequiredService<CentralSigningKeys>(), sp.GetRequiredService<CentralTrustedIssuers>(),
      sp.GetRequiredService<WhizbangCentralOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    services.TryAddSingleton<ICentralKeyDestroyer>(static sp => new PostgresCentralKeyDestroyer(
      sp.GetRequiredService<PostgresSubjectKeyStore>(), sp.GetRequiredService<ISubjectKeyCache>()));
    services.TryAddSingleton(static sp => new CentralKeyMigration(sp.GetRequiredService<PostgresSubjectKeyStore>(),
      sp.GetRequiredService<PostgresCentralDirectory>(), sp.GetRequiredService<CentralKeyProtection>()));
    services.TryAddSingleton<ICentralKeyBackend>(static sp => new KeyStoreCentralBackend(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ICentralKeyDestroyer>()));
    services.TryAddSingleton(static sp => new CentralMetrics(sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
    // #3066: after a destroy commits, the feed's new head goes out on the broker when a transport is registered; the
    // service's own eraser announces through it too, and the role's instances receive the notices like any service.
    services.TryAddSingleton(static sp => new CentralErasureNotifier(
      sp.GetService<ITransport>, sp.GetRequiredService<ISubjectKeyStore>(), sp.GetService<IServiceInstanceProvider>(),
      sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<SubjectDataProtectionMetrics>(),
      sp.GetRequiredService<ILogger<CentralErasureNotifier>>()));
    services.TryAddSingleton<ISubjectErasureAnnouncer>(static sp => sp.GetRequiredService<CentralErasureNotifier>());
    SubjectErasureNoticeWorker.Register(services);
    services.TryAddSingleton(static sp => new CentralServer {
      Directory = sp.GetRequiredService<ICentralDirectory>(),
      Tokens = sp.GetRequiredService<CentralTokenService>(),
      SigningKeys = sp.GetRequiredService<CentralSigningKeys>(),
      Store = sp.GetRequiredService<ISubjectKeyStore>(),
      Destroyer = sp.GetRequiredService<ICentralKeyDestroyer>(),
      Backend = sp.GetRequiredService<ICentralKeyBackend>(),
      Metrics = sp.GetRequiredService<CentralMetrics>(),
      Notifier = sp.GetRequiredService<CentralErasureNotifier>(),
      OperatingState = sp.GetRequiredService<IOperatingState>(),
      Logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Whizbang.Central"),
    });
    return services;
  }

  /// <summary>The key database's own key encryption key, with no vault registered: what wraps every key and the signing keys.</summary>
  internal static IMessageBodyKeyWrapper KeyWrapperOf(SubjectKeyDatabaseOptions options) =>
    new CentralKeyProtection(options, new WhizbangCentralOptions(), vault: null, catalog: null, TimeProvider.System).Wrapper;
}
