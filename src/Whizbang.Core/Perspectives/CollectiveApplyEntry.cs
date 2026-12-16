// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// A single entry in the compile-time dispatch table emitted by
/// <c>CollectiveApplyDiscoveryGenerator</c> (Slice 5). The projection
/// runner (Slice 7) iterates the registry to find the handler for an
/// incoming <see cref="ICollectiveEvent"/> and invokes it via
/// <see cref="Invoker"/> — no reflection, AOT-clean.
/// </summary>
/// <param name="ModelType">
/// The perspective's <c>TModel</c> (the rows the handler mutates).
/// Used to match a collective event against the projection table.
/// </param>
/// <param name="EventType">
/// The concrete <see cref="ICollectiveEvent"/> subtype this entry
/// responds to.
/// </param>
/// <param name="HandlerType">
/// The class declaring the <c>[CollectiveApplyFor]</c>-attributed method.
/// Resolved from DI at apply time and cast to <see cref="object"/>
/// before being handed to <see cref="Invoker"/>.
/// </param>
/// <param name="MethodName">
/// The handler method name (useful for diagnostics and source-link
/// tooling; the runtime invokes via <see cref="Invoker"/> instead of
/// reflecting on the name).
/// </param>
/// <param name="ScopeHandling">
/// How the framework composes the SQL UPDATE's WHERE clause for this
/// handler — see <see cref="CollectiveScopeHandling"/>.
/// </param>
/// <param name="SpecKind">
/// Which adapter pipeline executes the returned spec — see
/// <see cref="CollectiveSpecKind"/>.
/// </param>
/// <param name="Invoker">
/// Type-erased delegate that calls the handler's <c>Apply</c> method
/// with the right cast on both <paramref name="HandlerType"/> and the
/// event, threading the driver-bound <see cref="ICollectiveQuery"/> so the
/// handler's <c>Where</c> can reference sibling perspectives. The generator
/// emits a static lambda per entry — no reflection, AOT-clean by
/// construction. Handlers that don't need the query context simply ignore
/// the third argument.
/// </param>
/// <param name="BatchSizeOverride">
/// Per-handler override for <see cref="CollectiveDefaults.BatchSize"/>; <c>0</c> inherits the global
/// default. Emitted from <c>[CollectiveApplyFor(BatchSize = …)]</c>.
/// </param>
/// <param name="StatementTimeoutSecondsOverride">
/// Per-handler override for <see cref="CollectiveDefaults.StatementTimeoutSeconds"/>; <c>0</c> inherits the
/// global default. Emitted from <c>[CollectiveApplyFor(StatementTimeoutSeconds = …)]</c>.
/// </param>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_OneEntry_InvokesExecutorOnceAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveDispatcherTests.cs:DispatchAsync_TwoEntriesSameEventDifferentModels_FansOutAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveEventApplierTests.cs:ApplyAsync_EventTypeMismatch_ThrowsArgumentExceptionAsync</tests>
public sealed record CollectiveApplyEntry(
  Type ModelType,
  Type EventType,
  Type HandlerType,
  string MethodName,
  CollectiveScopeHandling ScopeHandling,
  CollectiveSpecKind SpecKind,
  Func<object, ICollectiveEvent, ICollectiveQuery, object> Invoker,
  int BatchSizeOverride = 0,
  int StatementTimeoutSecondsOverride = 0
) {
  /// <summary>
  /// The stable identity of this handler's apply of an event to its model: the handler type, the method and the model.
  /// The collective sink records how far each apply of a collective reached under this key (#1969), so two handlers that
  /// apply one event to one model keep their own progress.
  /// </summary>
  /// <remarks>
  /// The key is built from names, so it survives a restart and a redeploy. Renaming the handler type, the method or the
  /// model between an apply's attempts gives the retry a new key, and the retry then applies the collective in full again.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#resuming-an-apply</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveApplyEntryTests.cs:EntryKey_NamesTheHandlerTheMethodAndTheModelAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveApplyEntryTests.cs:EntryKey_DiffersForTwoMethodsOfOneHandlerAsync</tests>
  public string EntryKey =>
    TypeNameFormatter.FormatClrTypeName(HandlerType) + "." + MethodName + ":" + TypeNameFormatter.FormatClrTypeName(ModelType);

  /// <summary>The handler's <c>[CollectiveApplyFor(SoftDeletedRows = ...)]</c>; <c>Inherit</c> takes the consumer's default.</summary>
  public SoftDeletedRowTreatment SoftDeletedRowsOverride { get; init; }

  /// <summary>The handler's <c>[CollectiveApplyFor(ArchivedRows = ...)]</c>; <c>Inherit</c> takes the consumer's default.</summary>
  public AbsentRowTreatment ArchivedRowsOverride { get; init; }

  /// <summary>The handler's <c>[CollectiveApplyFor(EvictedRows = ...)]</c>; <c>Inherit</c> takes the consumer's default.</summary>
  public AbsentRowTreatment EvictedRowsOverride { get; init; }

  /// <summary>
  /// The generator's fingerprint of the handler method's code (#3028 addendum A.5): SHA-256, as lowercase hex, of the
  /// method's tokens with trivia removed, so a comment or a blank line changes nothing and any change to the code does.
  /// The startup drift report compares it with the value it stored the last time; null for an entry built by hand.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Generators.Tests/CollectiveApplyHandlerHashTests.cs</tests>
  public string? HandlerHash { get; init; }

  /// <summary>
  /// The perspective fan-out this entry applies (#2620), or <see langword="null"/> for a <c>[CollectiveApplyFor]</c>
  /// handler. Set by <see cref="PerspectiveFanOutEntry.ToCollectiveApplyEntry"/>.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#how-a-fan-out-applies-live</docs>
  public PerspectiveFanOutEntry? FanOut { get; init; }

  /// <summary>
  /// Whether this entry applies <paramref name="evt"/>: a handler applies a collective of its <see cref="EventType"/>, and
  /// a fan-out applies a <see cref="FanOutCollectiveEvent"/> that carries an event of its <see cref="EventType"/>. Neither
  /// applies the other's, so a type that is both a collective and fanned out runs each from its own row.
  /// </summary>
  /// <param name="evt">The event being dispatched.</param>
  /// <returns><see langword="true"/> when the dispatcher runs this entry for the event.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FanOutCollectiveDispatchTests.cs:AppliesTo_AFanOutEntry_AppliesOnlyToTheWrapperOfItsOwnEventTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FanOutCollectiveDispatchTests.cs:AppliesTo_ACollectiveEntry_NeverAppliesToAFanOutWrapperAsync</tests>
  public bool AppliesTo(ICollectiveEvent evt) {
    ArgumentNullException.ThrowIfNull(evt);
    return evt is FanOutCollectiveEvent fanOut
      ? FanOut is not null && EventType == fanOut.Event.GetType()
      : FanOut is null && EventType == evt.GetType();
  }
}
