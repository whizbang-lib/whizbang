// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The version of the rule that orders one origin's events within a stream (#2994). Every place that decides a stream
/// position takes the rule in force: the replay (<see cref="ReplayEventOrder"/>), the received-stream re-sequence
/// (<see cref="ReceivedStreamOrder"/>) and the SQL that stores a received stream.
/// </summary>
/// <remarks>
/// <para>
/// A rule version is kept for as long as an instance of a release that folds by it can still be live. A service's
/// instances share one store, so two instances folding by different rules would store one stream in two orders: the
/// rule in force is therefore the highest one every live instance of the service has reached
/// (<see cref="IStreamOrderRuleSource"/>), and it never goes back.
/// </para>
/// </remarks>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ReplayEventOrderVersionFirstTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamOrderRuleSourceTests.cs</tests>
public enum StreamOrderRule {
  /// <summary>
  /// Rule 1 (#2257, #2379, #2800): the origin's commit sequence first, then its stream version for an event published
  /// before its stamp, then the id. The rule of every release before #2994.
  /// </summary>
  SequenceFirst = 1,

  /// <summary>
  /// Rule 2 (#2994): two events that both carry an origin stream version are ordered by it. The origin's commit sequence
  /// decides only when either lacks a version, and the id stays the last tie-break. Commit sequences stamped before the
  /// stamper followed a stream's versions can be inverted within a stream; the version is the order the origin wrote
  /// and applied the stream in.
  /// </summary>
  VersionFirst = 2,
}

/// <summary>
/// Says which <see cref="StreamOrderRule"/> is in force for the store this service writes (#2994). A driver whose store
/// is shared by a fleet answers the highest rule every live instance has reached, read from the store. A host that
/// registers none (an in-memory store, a test host) has no earlier release to agree with, and every replay there takes
/// <see cref="StreamOrderRule.VersionFirst"/>.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:TheRuleSource_ReadsRuleOneUntilTheGateOpens_ThenRuleTwo_AndStopsAskingAsync</tests>
public interface IStreamOrderRuleSource {
  /// <summary>The rule in force now. Asked once at the start of each replay, never per event.</summary>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The rule every position decision of this replay takes.</returns>
  ValueTask<StreamOrderRule> CurrentAsync(CancellationToken cancellationToken = default);
}

/// <summary>Reads the <see cref="StreamOrderRule"/> in force for a host (#2994).</summary>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamOrderRuleSourceTests.cs</tests>
public static class StreamOrderRules {
  /// <summary>
  /// The rule every position decision of one replay takes: what the host's <see cref="IStreamOrderRuleSource"/> answers,
  /// or <see cref="StreamOrderRule.VersionFirst"/>, the accepted rule, for a host that registers none: its store is shared
  /// with no earlier release.
  /// </summary>
  /// <param name="services">The host's services.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The rule in force.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamOrderRuleSourceTests.cs:AHostWithNoRuleSource_TakesTheAcceptedRule_AndOneWithASourceTakesItsAnswerAsync</tests>
  public static ValueTask<StreamOrderRule> InForceAsync(IServiceProvider services, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(services);
    return services.GetService(typeof(IStreamOrderRuleSource)) is IStreamOrderRuleSource source
      ? source.CurrentAsync(cancellationToken)
      : ValueTask.FromResult(StreamOrderRule.VersionFirst);
  }
}
