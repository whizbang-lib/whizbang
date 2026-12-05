// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Rules;

/// <summary>
/// A version of the integrity rules on both axes (#2615): the rule-semantics version and the SQL eligibility rule's
/// version. Two services compare integrity under one such version, the highest both support.
/// </summary>
/// <param name="Semantics">The rule-semantics version (<see cref="RuleSemantics.VERSION"/> at most).</param>
/// <param name="EligibilitySql">The SQL eligibility rule's version (<see cref="RuleSemantics.ELIGIBILITY_SQL_VERSION"/> at most).</param>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/RuleNegotiationTests.cs</tests>
public readonly record struct RuleVersion(int Semantics, int EligibilitySql);

/// <summary>
/// The contiguous range of one axis's versions a service can compare under (#2615). Versions are dropped only from the
/// bottom, with the owner's approval each time, so the range never has holes.
/// </summary>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/RuleNegotiationTests.cs</tests>
public readonly record struct RuleVersionRange {
  /// <summary>A range from <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
  /// <param name="min">The oldest version, at least 1.</param>
  /// <param name="max">The newest version, at least <paramref name="min"/>.</param>
  /// <exception cref="ArgumentOutOfRangeException">The range is empty or starts below version 1.</exception>
  public RuleVersionRange(int min, int max) {
    ArgumentOutOfRangeException.ThrowIfLessThan(min, 1);
    ArgumentOutOfRangeException.ThrowIfLessThan(max, min);
    Min = min;
    Max = max;
  }

  /// <summary>The oldest version in the range.</summary>
  public int Min { get; }

  /// <summary>The newest version in the range.</summary>
  public int Max { get; }

  /// <summary>Whether <paramref name="version"/> is in the range.</summary>
  /// <param name="version">A version.</param>
  /// <returns>True when it is.</returns>
  public bool Contains(int version) => version >= Min && version <= Max;

  /// <summary>The highest version both ranges hold, or null when they share none.</summary>
  /// <param name="other">The other range.</param>
  /// <returns>The highest shared version, or null.</returns>
  public int? HighestSharedWith(RuleVersionRange other) {
    var highest = Math.Min(Max, other.Max);
    return highest >= Math.Max(Min, other.Min) ? highest : null;
  }

  /// <inheritdoc />
  public override string ToString() => Min == Max ? $"{Min}" : $"{Min}..{Max}";
}

/// <summary>
/// The rule versions one service can compare under (#2615): a range per axis. Each axis negotiates on its own, because
/// each rule step changes one axis and declares on its own what answering under the version before it costs (the
/// ledger <c>rule-versions.txt</c>).
/// </summary>
/// <param name="Semantics">The rule-semantics versions.</param>
/// <param name="EligibilitySql">The SQL eligibility rule's versions.</param>
/// <docs>resilience/stream-integrity#rule-version-negotiation</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/RuleNegotiationTests.cs</tests>
public sealed record RuleVersionSupport(RuleVersionRange Semantics, RuleVersionRange EligibilitySql) {
  /// <summary>
  /// What this release supports: rule semantics <see cref="RuleSemantics.MIN_VERSION"/> to <see cref="RuleSemantics.VERSION"/>,
  /// eligibility SQL <see cref="RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION"/> to <see cref="RuleSemantics.ELIGIBILITY_SQL_VERSION"/>.
  /// </summary>
  public static RuleVersionSupport Current { get; } = new(
    new RuleVersionRange(RuleSemantics.MIN_VERSION, RuleSemantics.VERSION),
    new RuleVersionRange(RuleSemantics.MIN_ELIGIBILITY_SQL_VERSION, RuleSemantics.ELIGIBILITY_SQL_VERSION));

  /// <summary>The support of a service that runs exactly one version: a peer on a release that advertises no range.</summary>
  /// <param name="version">The one version.</param>
  /// <returns>The support.</returns>
  public static RuleVersionSupport Exactly(RuleVersion version) => new(
    new RuleVersionRange(version.Semantics, version.Semantics),
    new RuleVersionRange(version.EligibilitySql, version.EligibilitySql));

  /// <summary>The newest version on both axes.</summary>
  public RuleVersion Max => new(Semantics.Max, EligibilitySql.Max);

  /// <summary>The oldest version on both axes: the floor.</summary>
  public RuleVersion Min => new(Semantics.Min, EligibilitySql.Min);

  /// <summary>Whether both axes of <paramref name="version"/> are supported.</summary>
  /// <param name="version">A version.</param>
  /// <returns>True when it is.</returns>
  public bool Contains(RuleVersion version) =>
    Semantics.Contains(version.Semantics) && EligibilitySql.Contains(version.EligibilitySql);

  /// <summary>The highest version both services support, axis by axis, or null when an axis shares none.</summary>
  /// <param name="other">The peer's support.</param>
  /// <returns>The version to compare under, or null.</returns>
  public RuleVersion? HighestSharedWith(RuleVersionSupport other) {
    ArgumentNullException.ThrowIfNull(other);
    return Semantics.HighestSharedWith(other.Semantics) is { } semantics
        && EligibilitySql.HighestSharedWith(other.EligibilitySql) is { } sql
      ? new RuleVersion(semantics, sql)
      : null;
  }

  /// <inheritdoc />
  public override string ToString() => $"semantics {Semantics}, eligibility SQL {EligibilitySql}";
}
