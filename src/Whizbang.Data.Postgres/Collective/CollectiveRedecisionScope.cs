// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// One apply a replay is asked to decide again on every row it replays (#3028 addendum A.6, D5): the collective and handler
/// it ran, and the coverage the decision is made under (a record soft-deleted at the cut, or away from its table when the
/// apply passed it, #3028 A.7).
/// </summary>
/// <param name="CollectiveId">The collective the apply ran.</param>
/// <param name="EntryKey">The apply's handler.</param>
/// <param name="Coverage">The coverage, bit-packed as <see cref="ResolvedCollectiveOptions.Coverage"/>.</param>
internal sealed record CollectiveRedecisionTarget(Guid CollectiveId, string EntryKey, short Coverage);

/// <summary>
/// What a recapture's delta or the legacy settling pass asks the replays in its flow to decide again (#3028 addendum A.6,
/// D5): the applies of one model, by id. A legacy request names applies recorded before stamping, which the replay then
/// leaves out of the rule before stamping and decides at their commit-order cut instead.
/// </summary>
/// <param name="Model">The model's CLR name, as its stamps record it.</param>
/// <param name="Applies">The applies, by id.</param>
/// <param name="Legacy">Whether the applies were recorded before stamping.</param>
internal sealed record CollectiveRedecisionRequest(
  string Model, IReadOnlyDictionary<long, CollectiveRedecisionTarget> Applies, bool Legacy);

/// <summary>
/// Carries a <see cref="CollectiveRedecisionRequest"/> to the collective replay applier through the runner's replay, which
/// knows nothing of it, as <see cref="CollectiveRowDecisions"/> carries a write's decisions to its store.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
internal static class CollectiveRedecisionScope {
  private static readonly AsyncLocal<CollectiveRedecisionRequest?> _current = new();

  /// <summary>The request this flow carries for <paramref name="model"/>, or null.</summary>
  /// <param name="model">The model's CLR name.</param>
  /// <returns>The request, or null.</returns>
  public static CollectiveRedecisionRequest? For(string model) =>
    _current.Value is { } request && string.Equals(request.Model, model, StringComparison.Ordinal) ? request : null;

  /// <summary>Carries <paramref name="request"/> in this flow until the handle is disposed.</summary>
  /// <param name="request">The request.</param>
  /// <returns>A handle that restores what this flow carried before.</returns>
  public static IDisposable Begin(CollectiveRedecisionRequest request) {
    ArgumentNullException.ThrowIfNull(request);
    var outer = _current.Value;
    _current.Value = request;
    return new Handle(outer);
  }

  private sealed class Handle(CollectiveRedecisionRequest? outer) : IDisposable {
    public void Dispose() => _current.Value = outer;
  }
}
