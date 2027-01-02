// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Whizbang.Rules;

namespace Whizbang.Contracts;

/// <summary>
/// One version of the shared contracts, axis by axis (#3536). A service and a tool that reads a running system agree
/// on one such version, the highest both support, before the tool computes anything the service also computes.
/// </summary>
/// <param name="Naming">The naming version (<see cref="ContractSemantics.NAMING_VERSION"/> at most).</param>
/// <docs>fundamentals/contracts/shared-contracts#versions</docs>
/// <tests>tests/Whizbang.Contracts.Tests/ContractVersionTests.cs</tests>
public readonly record struct ContractVersion(int Naming) {
  /// <summary>
  /// The fingerprint of the version: the first 16 lowercase hex digits of the SHA-256 of every axis and its version.
  /// Two sides on the same version of every axis have the same fingerprint.
  /// </summary>
  /// <returns>The fingerprint.</returns>
  public string Fingerprint() {
    var text = string.Create(CultureInfo.InvariantCulture, $"naming={Naming}");
    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
  }

  /// <inheritdoc />
  public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"naming {Naming}");
}

/// <summary>
/// The contract versions one side supports (#3536): a contiguous range per axis. Each axis negotiates on its own,
/// with the range type and the rule the integrity rules use (<see cref="RuleVersionRange.HighestSharedWith"/>).
/// </summary>
/// <param name="Naming">The naming versions.</param>
/// <docs>fundamentals/contracts/shared-contracts#a-reader-on-another-version</docs>
/// <tests>tests/Whizbang.Contracts.Tests/ContractVersionTests.cs</tests>
public sealed record ContractVersionSupport(RuleVersionRange Naming) {
  /// <summary>
  /// What this release supports: naming <see cref="ContractSemantics.MIN_NAMING_VERSION"/> to
  /// <see cref="ContractSemantics.NAMING_VERSION"/>.
  /// </summary>
  public static ContractVersionSupport Current { get; } = new(
    new RuleVersionRange(ContractSemantics.MIN_NAMING_VERSION, ContractSemantics.NAMING_VERSION));

  /// <summary>The support of a side that runs exactly one version: one that advertises no range.</summary>
  /// <param name="version">The one version.</param>
  /// <returns>The support.</returns>
  public static ContractVersionSupport Exactly(ContractVersion version) =>
    new(new RuleVersionRange(version.Naming, version.Naming));

  /// <summary>The newest version on every axis.</summary>
  public ContractVersion Max => new(Naming.Max);

  /// <summary>The oldest version on every axis: the floor.</summary>
  public ContractVersion Min => new(Naming.Min);

  /// <summary>Whether every axis of <paramref name="version"/> is supported.</summary>
  /// <param name="version">A version.</param>
  /// <returns>True when it is.</returns>
  public bool Contains(ContractVersion version) => Naming.Contains(version.Naming);

  /// <summary>
  /// The highest version both sides support, axis by axis, or null when an axis shares none. A reader that gets null
  /// does not compute for that service what the axis covers: it shows what the service itself reports and says why
  /// the rest is not shown.
  /// </summary>
  /// <param name="other">The other side's support.</param>
  /// <returns>The version to work under, or null.</returns>
  public ContractVersion? HighestSharedWith(ContractVersionSupport other) {
    ArgumentNullException.ThrowIfNull(other);
    return Naming.HighestSharedWith(other.Naming) is { } naming ? new ContractVersion(naming) : null;
  }

  /// <inheritdoc />
  public override string ToString() => $"naming {Naming}";
}
