// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;

namespace Whizbang.Central;

/// <summary>
/// Settings of the central service, bound from <c>Whizbang:Central</c> (environment form <c>Whizbang__Central__Issuer</c>
/// and so on). Code set in the registration's callback wins over configuration. The key database the service keeps keys in
/// is configured as for the separate-database key store (<c>Whizbang:DataProtection:KeyDatabase</c>).
/// </summary>
/// <docs>fundamentals/security/central-service#server-configuration</docs>
/// <tests>tests/Whizbang.Central.Tests/CentralEnrollmentRulesTests.cs</tests>
public sealed class WhizbangCentralOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:Central";

  /// <summary>
  /// The issuer every access token names, and the audience a service's assertion must name (<c>Whizbang:Central:Issuer</c>,
  /// default <c>whizbang-central</c>). Clients name it as <c>Whizbang:Central:Client:Audience</c>.
  /// </summary>
  public string Issuer { get; set; } = "whizbang-central";

  /// <summary>How long an access token lives (<c>Whizbang:Central:AccessTokenLifetime</c>, default 15 minutes): the longest a revoked credential's last token still works.</summary>
  public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

  /// <summary>
  /// How long one signing key signs before a new one takes over (<c>Whizbang:Central:SigningKeyRotation</c>, default one
  /// day). A retired key stays published until the last token it signed has expired.
  /// </summary>
  public TimeSpan SigningKeyRotation { get; set; } = TimeSpan.FromDays(1);

  /// <summary>The clock difference tolerated between services (<c>Whizbang:Central:ClockSkew</c>, default one minute).</summary>
  public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>The name of the key backend that keeps its key encryption key in the key database's own configuration: <c>key-database</c>.</summary>
  public const string KEY_DATABASE_BACKEND = "key-database";

  /// <summary>
  /// The key backend new keys are wrapped under (<c>Whizbang:Central:KeyBackend</c>, #3065): <see cref="KEY_DATABASE_BACKEND"/>
  /// (the key encryption key configured as <c>Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey</c>) or a vault's name
  /// (<see cref="ICentralKeyVault.Name"/>, for example <c>azure-key-vault</c>). Unset, it is the registered vault, or the key
  /// database when none is registered. Every other configured backend stays readable, so a backend migration's source keeps
  /// serving the keys not yet re-wrapped; reads try this backend first, then the others.
  /// </summary>
  public string? KeyBackend { get; set; }

  /// <summary>
  /// How long an instance keeps the key a vault unwrapped for it before asking the vault again
  /// (<c>Whizbang:Central:VaultKeyLifetime</c>, default one hour, #3065): the longest a disabled or revoked vault key goes
  /// on being used. Data keys are wrapped under that key in process, so the vault is asked once per lifetime, never per key.
  /// </summary>
  public TimeSpan VaultKeyLifetime { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The external issuers whose tokens a service may exchange (<c>Whizbang:Central:TrustedIssuers:{n}:...</c>): a cloud
  /// identity such as Entra workload identity. Each identity must still be mapped to an enrolled service; an unmapped one
  /// is refused.
  /// </summary>
  public IList<CentralTrustedIssuer> TrustedIssuers { get; } = [];

  /// <summary>Reads the options from <c>Whizbang:Central</c>; absent keys keep their defaults.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <returns>The options.</returns>
  internal static WhizbangCentralOptions Read(IConfiguration? configuration) {
    var options = new WhizbangCentralOptions();
    if (configuration?.GetSection(SECTION) is not { } section) {
      return options;
    }
    options.Issuer = section["Issuer"] ?? options.Issuer;
    options.AccessTokenLifetime = _time(section["AccessTokenLifetime"]) ?? options.AccessTokenLifetime;
    options.SigningKeyRotation = _time(section["SigningKeyRotation"]) ?? options.SigningKeyRotation;
    options.ClockSkew = _time(section["ClockSkew"]) ?? options.ClockSkew;
    options.KeyBackend = section["KeyBackend"] is { Length: > 0 } backend ? backend : null;
    options.VaultKeyLifetime = _time(section["VaultKeyLifetime"]) ?? options.VaultKeyLifetime;
    foreach (var issuer in section.GetSection("TrustedIssuers").GetChildren()) {
      options.TrustedIssuers.Add(new CentralTrustedIssuer {
        Issuer = issuer["Issuer"] ?? string.Empty,
        Audience = issuer["Audience"] ?? string.Empty,
        JwksUri = issuer["JwksUri"] is { Length: > 0 } uri ? new Uri(uri, UriKind.Absolute) : null,
        Jwks = issuer["Jwks"],
        SubjectClaim = issuer["SubjectClaim"] ?? CentralTrustedIssuer.DEFAULT_SUBJECT_CLAIM,
      });
    }
    return options;
  }

  private static TimeSpan? _time(string? value) =>
    string.IsNullOrEmpty(value) ? null : TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// An external token issuer the central service trusts (#2852), for services that authenticate with a cloud identity. A
/// token from it is accepted only when it is signed by one of the issuer's published keys, names the configured audience
/// and is unexpired, and only for an identity mapped to an enrolled service.
/// </summary>
/// <docs>fundamentals/security/central-service#cloud-identity</docs>
/// <tests>tests/Whizbang.Central.Tests/CentralTokenServiceTests.cs</tests>
public sealed class CentralTrustedIssuer {
  /// <summary>The claim that names the identity unless configured: <c>sub</c>.</summary>
  public const string DEFAULT_SUBJECT_CLAIM = "sub";

  /// <summary>The issuer, exactly as its tokens' <c>iss</c> claim names it.</summary>
  public string Issuer { get; set; } = string.Empty;

  /// <summary>The audience its tokens must name: the central service's application id at that issuer.</summary>
  public string Audience { get; set; } = string.Empty;

  /// <summary>Where the issuer publishes its signing keys (a JSON Web Key Set), fetched and refreshed when a token names an unknown key.</summary>
  public Uri? JwksUri { get; set; }

  /// <summary>The issuer's signing keys as a JSON Web Key Set, inline; used instead of <see cref="JwksUri"/> when set.</summary>
  public string? Jwks { get; set; }

  /// <summary>The claim that names the identity (default <c>sub</c>; Entra's object id is <c>oid</c>).</summary>
  public string SubjectClaim { get; set; } = DEFAULT_SUBJECT_CLAIM;
}
