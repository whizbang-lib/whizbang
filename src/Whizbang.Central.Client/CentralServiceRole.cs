// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Client;

/// <summary>
/// Present in a service's container when the service holds the central role (<c>AddWhizbangCentral</c>, #2852): it serves
/// the key store to the deployment and reaches its own keys in process. A service holding the role registers no
/// central-service client: registering both fails at startup, since its own keys would then be fetched over HTTP from
/// itself or from another central service.
/// </summary>
/// <docs>fundamentals/security/central-service#hosting-shapes</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralClientRegistrationTests.cs</tests>
public sealed class CentralServiceRole {
  /// <summary>The one instance a container holds.</summary>
  public static CentralServiceRole Instance { get; } = new();

  private CentralServiceRole() {
  }
}

/// <summary>Present in a service's container when it registered the central-service client.</summary>
internal sealed class CentralClientRegistration {
  internal static CentralClientRegistration Instance { get; } = new();

  private CentralClientRegistration() {
  }

  internal const string CONFLICT =
    "This service registers both the central service (AddWhizbangCentral) and a central-service client "
    + "(AddWhizbangCentralClient). A service holding the central role reaches its own keys in process and every other "
    + "service points its client at it, so register one or the other.";
}
