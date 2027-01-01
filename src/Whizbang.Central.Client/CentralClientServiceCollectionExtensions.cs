// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Startup;

namespace Whizbang.Central.Client;

/// <summary>Registers the central-service client.</summary>
/// <docs>fundamentals/security/central-service#the-client</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralClientRegistrationTests.cs</tests>
public static class CentralClientServiceCollectionExtensions {
  /// <summary>
  /// Reaches subject keys through the central service (#2852): binds <see cref="CentralClientOptions"/> from
  /// <c>Whizbang:Central:Client</c>, then applies <paramref name="configure"/>; registers <see cref="CentralSubjectKeyStore"/>
  /// as the service's <see cref="ISubjectKeyStore"/> (with the key cache over it), the <see cref="ICentralTokenSource"/>, the
  /// <c>whizbang-central</c> health check and the <c>CentralKeyStore</c> startup step. The erasure feed's head that every
  /// key response carries wakes the service's <see cref="SubjectErasureFollower"/>, so an erasure is pulled at once; with a
  /// transport registered, so does the central service's erasure notification on the broker (#3066), which reaches a
  /// service that makes no key calls. The HTTP client is Whizbang
  /// infrastructure: no operating mode holds it, since a service that processes anything needs its keys.
  /// </summary>
  /// <remarks>
  /// The token source is the first of: one the application registered; a cloud identity when
  /// <see cref="CentralClientOptions.TokenScope"/> is set and a <see cref="TokenCredential"/> is registered
  /// (<see cref="TokenCredentialTokenSource"/>); otherwise the key-pair credential (<see cref="CredentialExchangeTokenSource"/>).
  /// A service holding the central role (<c>AddWhizbangCentral</c>) cannot also register the client. A second call adds nothing.
  /// </remarks>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Sets options in code; wins over configuration.</param>
  /// <returns>The service collection.</returns>
  /// <exception cref="InvalidOperationException">The service holds the central role.</exception>
  public static IServiceCollection AddWhizbangCentralClient(this IServiceCollection services, Action<CentralClientOptions>? configure = null) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Any(static d => d.ServiceType == typeof(CentralServiceRole))) {
      throw new InvalidOperationException(CentralClientRegistration.CONFLICT);
    }
    if (services.Any(static d => d.ServiceType == typeof(CentralClientRegistration))) {
      return services;
    }
    services.AddSingleton(CentralClientRegistration.Instance);
    services.AddSingleton(sp => {
      var options = CentralClientOptions.Read(sp.GetService<IConfiguration>());
      configure?.Invoke(options);
      if (options.Address is null) {
        throw new InvalidOperationException(
          $"The central-service client has no address: set {CentralClientOptions.SECTION}:Address to the central service's URL.");
      }
      return options;
    });
    services.AddHttpClient(CentralRoutes.HTTP_CLIENT)
      .ConfigureHttpClient(static (sp, client) => {
        var options = sp.GetRequiredService<CentralClientOptions>();
        client.BaseAddress = options.Address;
        client.Timeout = options.Timeout;
      })
      .AsWhizbangInfrastructure();
    services.TryAddSingleton<ICentralTokenSource>(static sp => _tokenSource(sp));
    // The feed's head each answer carries wakes the service's erasure follower (#2852), resolved when the first answer
    // arrives: the follower reads the feed through this store, so it cannot be resolved while the store is built.
    services.AddWhizbangSubjectKeyStore(static sp =>
      new CentralSubjectKeyStore(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ICentralTokenSource>()) {
        ErasureSequenceSeen = sequence => sp.GetRequiredService<SubjectErasureFollower>().SequenceSeen(sequence),
      });
    // #3066: with a transport registered, the central service's erasure notices wake the follower at once.
    SubjectErasureNoticeWorker.Register(services);
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupStep, CentralKeyStoreStartupStep>(static sp =>
      new CentralKeyStoreStartupStep(sp.GetRequiredService<ICentralTokenSource>(), sp.GetRequiredService<CentralClientOptions>())));
    services.AddHealthChecks().Add(new HealthCheckRegistration(CentralServiceHealthCheck.NAME,
      static sp => new CentralServiceHealthCheck(sp.GetRequiredService<IHttpClientFactory>()), failureStatus: null, tags: ["whizbang", "central"]));
    return services;
  }

  private static ICentralTokenSource _tokenSource(IServiceProvider services) {
    var options = services.GetRequiredService<CentralClientOptions>();
    var httpClients = services.GetRequiredService<IHttpClientFactory>();
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    return !string.IsNullOrWhiteSpace(options.TokenScope) && services.GetService<TokenCredential>() is { } credential
      ? new TokenCredentialTokenSource(httpClients, credential, options.TokenScope, clock)
      : new CredentialExchangeTokenSource(httpClients, options, clock);
  }
}
