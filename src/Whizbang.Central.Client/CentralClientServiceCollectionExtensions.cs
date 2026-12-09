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
  /// <c>whizbang-central</c> health check and the <c>CentralKeyStore</c> startup step. The HTTP client is Whizbang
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
    throw new NotImplementedException();
  }

  private static ICentralTokenSource _tokenSource(IServiceProvider services) {
    throw new NotImplementedException();
  }
}
