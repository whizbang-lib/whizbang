// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Whizbang.Core.Configuration;

namespace Whizbang.Central.Client;

/// <summary>
/// Settings of the central-service client, bound from <c>Whizbang:Central:Client</c> (environment form
/// <c>Whizbang__Central__Client__Address</c> and so on). Code set in the registration's callback wins over configuration.
/// </summary>
/// <docs>fundamentals/security/central-service#client-configuration</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralClientRegistrationTests.cs</tests>
public sealed class CentralClientOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:Central:Client";

  /// <summary>The central service's address (<c>Whizbang:Central:Client:Address</c>), for example <c>https://central.internal</c>. Required.</summary>
  public Uri? Address { get; set; }

  /// <summary>This service's enrolled name (<c>Whizbang:Central:Client:Service</c>): the identity its assertions claim.</summary>
  public string? Service { get; set; }

  /// <summary>The id of this service's enrolled credential (<c>Whizbang:Central:Client:CredentialId</c>), returned by enrollment.</summary>
  public Guid? CredentialId { get; set; }

  /// <summary>
  /// The credential's private key, an ECDSA P-256 key in PEM (<c>Whizbang:Central:Client:PrivateKey</c>), from a secret
  /// store, never from source. Only its public half is enrolled; the private half never leaves the service.
  /// </summary>
  public SensitiveString? PrivateKey { get; set; }

  /// <summary>
  /// The scope to ask a cloud identity for (<c>Whizbang:Central:Client:TokenScope</c>) when the service authenticates with
  /// a <c>TokenCredential</c> instead of a key pair, for example <c>api://whizbang-central/.default</c>.
  /// </summary>
  public string? TokenScope { get; set; }

  /// <summary>
  /// The central service's issuer name (<c>Whizbang:Central:Client:Audience</c>, default <c>whizbang-central</c>): the
  /// audience a service's assertion names. It matches the central service's <c>Whizbang:Central:Issuer</c>.
  /// </summary>
  public string Audience { get; set; } = CentralRoutes.DEFAULT_ISSUER;

  /// <summary>How long one call to the central service may take before it counts as unavailable (<c>Whizbang:Central:Client:Timeout</c>, default 10 seconds).</summary>
  public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>Reads the options from <c>Whizbang:Central:Client</c>; absent keys keep their defaults.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <returns>The options.</returns>
  internal static CentralClientOptions Read(IConfiguration? configuration) {
    var options = new CentralClientOptions();
    if (configuration?.GetSection(SECTION) is not { } section) {
      return options;
    }
    if (section["Address"] is { Length: > 0 } address) {
      options.Address = new Uri(address, UriKind.Absolute);
    }
    options.Service = section["Service"] ?? options.Service;
    if (section["CredentialId"] is { Length: > 0 } credential) {
      options.CredentialId = Guid.Parse(credential, System.Globalization.CultureInfo.InvariantCulture);
    }
    options.PrivateKey = SensitiveString.From(section["PrivateKey"]) ?? options.PrivateKey;
    options.TokenScope = section["TokenScope"] ?? options.TokenScope;
    options.Audience = section["Audience"] ?? options.Audience;
    if (section["Timeout"] is { Length: > 0 } timeout) {
      options.Timeout = TimeSpan.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);
    }
    return options;
  }
}
