// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// One apply of a collective that still needs the stream the collective is stored on (#3028 D8): it holds stamps (a replay
/// of a record it reached folds its setters, read from the collective), an open absence awaits it (a record that left
/// before it passed catches it up at its return), or it is stamped and still unfinished (it will stamp the records it has
/// still to reach).
/// </summary>
/// <param name="StreamId">The stream the collective is stored on.</param>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="CollectiveId">The collective's event id.</param>
/// <param name="EntryKey">The handler and model of the apply.</param>
/// <param name="Tenant">The tenant the apply recorded, or null.</param>
/// <param name="HoldsStamps">True when a stamp still names the apply.</param>
/// <param name="Awaited">True when an open absence may still need the apply.</param>
/// <param name="Unfinished">True when the apply stamps and has not finished.</param>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CollectiveStreamRetainedExceptionTests.cs</tests>
public sealed record CollectiveStreamDependent(
  Guid StreamId, long ApplyId, Guid CollectiveId, string EntryKey, string? Tenant, bool HoldsStamps, bool Awaited, bool Unfinished) {
  /// <summary>Why the apply still needs its collective's stream, in words: stamps, an absence, unfinished.</summary>
  public string Why => string.Join(", ", new[] {
    HoldsStamps ? "holds stamps" : null,
    Awaited ? "awaited by an absent record" : null,
    Unfinished ? "unfinished" : null,
  }.Where(static reason => reason is not null));

  /// <inheritdoc />
  public override string ToString() =>
    string.Create(CultureInfo.InvariantCulture,
      $"apply {ApplyId} of collective {CollectiveId} ({EntryKey}{(Tenant is null ? "" : ", tenant " + Tenant)}) on stream {StreamId}: {Why}");
}

/// <summary>
/// An operator purge of a collective's stream refused because an apply of the collective still needs it (#3028 D8): a
/// replay of a record the apply reached reads the collective's setters from it, and nothing else holds them. Collective
/// streams are never purged automatically; a purge that must go ahead regardless sets
/// <see cref="StreamPurgeRequest.ForceCollectiveLoss"/>, which records a loss report naming the same applies.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CollectiveStreamRetainedExceptionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
public sealed class CollectiveStreamRetainedException : InvalidOperationException {
  /// <summary>The applies that still need the streams, each naming its stream.</summary>
  public IReadOnlyList<CollectiveStreamDependent> Dependents { get; } = [];

  /// <summary>A purge refused because of <paramref name="dependents"/>, which the message names.</summary>
  /// <param name="dependents">The applies that still need the streams.</param>
  public CollectiveStreamRetainedException(IReadOnlyList<CollectiveStreamDependent> dependents)
    : base(_describe(dependents)) {
    Dependents = dependents;
  }

  /// <summary>A refused purge.</summary>
  public CollectiveStreamRetainedException() : base("A purge of a collective's stream was refused: an apply of the collective still needs it.") { }

  /// <summary>A refused purge.</summary>
  /// <param name="message">The message.</param>
  public CollectiveStreamRetainedException(string message) : base(message) { }

  /// <summary>A refused purge.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public CollectiveStreamRetainedException(string message, Exception innerException) : base(message, innerException) { }

  private static string _describe(IReadOnlyList<CollectiveStreamDependent> dependents) {
    ArgumentNullException.ThrowIfNull(dependents);
    var count = dependents.Count.ToString(CultureInfo.InvariantCulture);
    return "The purge was refused: " + count + " apply(ies) of collectives stored on the stream(s) still need them, and a "
      + "replay of a record they reached reads the collective from there (#3028 D8). Set StreamPurgeRequest.ForceCollectiveLoss "
      + "to purge anyway and record a loss report. " + string.Join("; ", dependents);
  }
}
