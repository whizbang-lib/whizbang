// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Rules;

/// <summary>
/// The declared eligibility rules of one event type (#2362): the fields that decide whether an event of the type should
/// exist, and so whether an integrity digest counts it. Two services that count a shared type must hold the same rules
/// for it; the pair guard compares <see cref="Hash"/> per shared type.
/// </summary>
/// <remarks>
/// Only rules are here, never timing: when a service physically deletes an event (its idle gate, its end-of-life
/// triggers, a rewind grace, a time to live) is local and may differ between services. What decides whether the event
/// is counted at all is a rule.
/// </remarks>
/// <param name="TypeName">The event type's name without its assembly (<c>Ns.Type</c>, <c>Ns.Outer+Nested</c>).</param>
/// <docs>resilience/stream-integrity#rule-fingerprint</docs>
/// <tests>tests/Whizbang.Core.Tests/Rules/TypeRulesTests.cs</tests>
public sealed record TypeRules(string TypeName) {
  /// <summary>The type's ephemeral mode (<c>destruction;storage</c>), or null when it is sourced.</summary>
  public string? Ephemeral { get; init; }

  /// <summary>Whether the type is superseding (latest wins).</summary>
  public bool Superseding { get; init; }

  /// <summary>The superseding group, or null when the type is its own group.</summary>
  public string? SupersedingGroup { get; init; }

  /// <summary>The superseding key property, or null for one key per stream.</summary>
  public string? SupersedingKey { get; init; }

  /// <summary>Whether an event of the type ends its stream.</summary>
  public bool Terminal { get; init; }

  /// <summary>The end-of-life action of the streams the type opens, or null when it has no policy.</summary>
  public string? EndOfLife { get; init; }

  /// <summary>Whether no integrity digest ever counts the type (the audit system events).</summary>
  public bool DigestExempt { get; init; }

  /// <summary>
  /// Whether the application deleted the type and declared it retired (#2329): no digest counts it, the receive boundary
  /// discards it, and maintenance purges its stored events.
  /// </summary>
  public bool Retired { get; init; }

  /// <summary>The rules as one canonical line: every field, in a fixed order, so equal rules write equal text.</summary>
  /// <returns>The canonical text.</returns>
  public string Canonical() =>
    string.Create(CultureInfo.InvariantCulture,
      $"type={TypeName};ephemeral={Ephemeral};superseding={Superseding};group={SupersedingGroup};key={SupersedingKey};"
      + $"terminal={Terminal};end_of_life={EndOfLife};digest_exempt={DigestExempt};retired={Retired}");

  /// <summary>
  /// The rules as one canonical line in the form of a rule-semantics version (#2615), so a pair that negotiates an older
  /// version compares the text that version's releases hash. Each form is frozen: version 2 is the text releases before
  /// #2329 wrote, without <c>retired=</c>; the current version is <see cref="Canonical()"/>.
  /// </summary>
  /// <param name="semanticsVersion">A supported rule-semantics version.</param>
  /// <returns>The canonical text, or null when the rules cannot be written in that form (a retired type, before #2329).</returns>
  /// <exception cref="ArgumentOutOfRangeException">The version is not one this release supports.</exception>
  public string? Canonical(int semanticsVersion) => semanticsVersion switch {
    RuleSemantics.VERSION => Canonical(),
    2 => Retired ? null : string.Create(CultureInfo.InvariantCulture,
      $"type={TypeName};ephemeral={Ephemeral};superseding={Superseding};group={SupersedingGroup};key={SupersedingKey};"
      + $"terminal={Terminal};end_of_life={EndOfLife};digest_exempt={DigestExempt}"),
    _ => throw new ArgumentOutOfRangeException(nameof(semanticsVersion), semanticsVersion,
      "Not a rule-semantics version this release supports."),
  };

  /// <summary>The rules' hash: the first 16 lowercase hex digits of the SHA-256 of <see cref="Canonical()"/>.</summary>
  /// <returns>The hash.</returns>
  public string Hash() => RuleHashing.Short(Canonical());

  /// <summary>
  /// The rules' hash in the form of a rule-semantics version (#2615). Rules that version cannot write (a retired type,
  /// before #2329) hash a marker no declared type's text can equal, so a peer on that version that still declares the
  /// type reports it as differing, and two sides that both retired it agree.
  /// </summary>
  /// <param name="semanticsVersion">A supported rule-semantics version.</param>
  /// <returns>The hash.</returns>
  public string Hash(int semanticsVersion) =>
    RuleHashing.Short(Canonical(semanticsVersion)
      ?? string.Create(CultureInfo.InvariantCulture, $"type={TypeName};no_form={semanticsVersion}"));
}
