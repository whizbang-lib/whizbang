// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Startup;

namespace Whizbang.Central.Client;

/// <summary>
/// The <c>CentralKeyStore</c> startup step (#2852): before the instance is ready, the central service must answer, and
/// accept this service's credential. A service whose key store cannot be reached would otherwise become ready and then
/// fail every protected write and hold every protected read; it fails start instead, naming the address and why.
/// </summary>
/// <param name="tokens">The service's access tokens: getting one is the round trip that proves the store is reachable and the credential accepted.</param>
/// <param name="options">The client settings.</param>
/// <docs>fundamentals/security/central-service#readiness</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralClientRegistrationTests.cs</tests>
public sealed class CentralKeyStoreStartupStep(ICentralTokenSource tokens, CentralClientOptions options) : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "CentralKeyStore";

  private readonly ICentralTokenSource _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
  private readonly CentralClientOptions _options = options ?? throw new ArgumentNullException(nameof(options));

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    await _tokens.GetAccessTokenAsync(refresh: false, cancellationToken).ConfigureAwait(false);
    return new StartupStepReport(StartupStepOutcome.Completed, $"The central service at {_options.Address} answered and accepted this service's credential.");
  }
}
