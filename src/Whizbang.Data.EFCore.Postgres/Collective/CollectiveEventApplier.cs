// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Collective;

/// <summary>
/// End-to-end coordinator for applying a single
/// <see cref="ICollectiveEvent"/> against an EF Core-backed perspective.
/// Composes the four pieces lined up by Slices 1–6 into one call:
/// </summary>
/// <list type="number">
///   <item><description>Validates the entry from <c>CollectiveApplyRegistry</c> matches the event.</description></item>
///   <item><description>Validates the resolver matches the event's <see cref="ICollectiveScope.ScopeKind"/>.</description></item>
///   <item><description>Enters the scope's ambient <c>ScopeContextAccessor</c> (re-entrance safe).</description></item>
///   <item><description>Invokes the perspective handler via the entry's static <see cref="CollectiveApplyEntry.Invoker"/> delegate.</description></item>
///   <item><description>Hands the resulting <see cref="ICollectiveSpec{TModel}"/> to <see cref="EFCoreCollectiveAdapter{TModel}.ExecuteAsync"/> with the resolver's <c>ScopeFilter</c>, the event's <see cref="ICollectiveEvent.MatchedStreamIds"/>, and the event's id.</description></item>
/// </list>
/// <remarks>
/// <para>
/// Generic over <typeparamref name="TModel"/> so callers compose with the
/// type they know at compile time. Production wiring into
/// <c>PerspectiveWorker</c> (or an equivalent host) is the next slice —
/// that's where the type-erased dispatch (look up entry by
/// <see cref="ICollectiveEvent"/> runtime type, fan out to the right
/// generic instance of this class) lives.
/// </para>
/// <para>
/// Validation failures throw <see cref="ArgumentException"/> at the
/// site rather than silently no-op'ing: a wrong entry / wrong resolver
/// indicates a misconfigured registry or DI dispatch, not a domain
/// concern, and silently dropping the apply would corrupt the
/// projection state without telling anyone.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The perspective model the collective event mutates.</typeparam>
/// <docs>fundamentals/messaging/collective-events</docs>
[SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Matches the established Whizbang.Data.EFCore.Postgres pattern for generic-over-TModel static helpers (e.g. EFCoreCollectiveAdapter<TModel> from Slice 6).")]
public static class CollectiveEventApplier<TModel> where TModel : class {
  /// <summary>
  /// Apply a collective event against the EF-backed perspective.
  /// </summary>
  /// <param name="entry">Compile-time entry from <c>CollectiveApplyRegistry</c> describing the handler.</param>
  /// <param name="handlerInstance">DI-resolved instance of the entry's <c>HandlerType</c>. Passed as <see cref="object"/> because the entry's <see cref="CollectiveApplyEntry.Invoker"/> is type-erased.</param>
  /// <param name="evt">The collective event being applied.</param>
  /// <param name="resolver">DI-resolved <see cref="ICollectiveScopeResolver"/> whose <see cref="ICollectiveScopeResolver.ScopeKind"/> matches <paramref name="evt"/>.</param>
  /// <param name="dbContext">EF Core context that holds the perspective table.</param>
  /// <param name="collectiveEventId">Unique id of this collective event: the apply's progress record is kept under it and the entry's
  /// <see cref="CollectiveApplyEntry.EntryKey"/>, so a retry resumes after the last committed batch (#1969), and it is emitted in
  /// the apply-completion telemetry (which event mutated how many rows).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows the SQL UPDATE mutated.</returns>
#pragma warning disable S107 // Apply-chain seam threads the full dispatch context (entry, session, hooks, per-batch callback) — a parameter object would ripple through every driver and fake for no call-site gain
  public static async Task<int> ApplyAsync(
      CollectiveApplyEntry entry,
      object handlerInstance,
      ICollectiveEvent evt,
      ICollectiveScopeResolver resolver,
      DbContext dbContext,
      Guid collectiveEventId,
      CollectiveDefaults options,
      CollectiveApplyHookRegistry? hookRegistry = null,
      Func<CancellationToken, ValueTask>? onBatchApplied = null,
      CancellationToken cancellationToken = default) {
#pragma warning restore S107

    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(handlerInstance);
    ArgumentNullException.ThrowIfNull(evt);
    ArgumentNullException.ThrowIfNull(resolver);
    ArgumentNullException.ThrowIfNull(dbContext);
    ArgumentNullException.ThrowIfNull(options);

    // Validate: the entry must match the event's concrete type and the
    // model we're generic over.
    // #2620: a fan-out entry applies the fan-out wrapper of its event, never the event itself (CollectiveApplyEntry.AppliesTo).
    if (!entry.AppliesTo(evt)) {
      throw new ArgumentException(
        $"Entry's EventType {TypeNameFormatter.DisplayName(entry.EventType)} does not match the supplied event type {TypeNameFormatter.DisplayName(evt.GetType())}. Registry lookup or dispatch routing is wrong.",
        nameof(entry));
    }
    if (entry.ModelType != typeof(TModel)) {
      throw new ArgumentException(
        $"Entry's ModelType {TypeNameFormatter.DisplayName(entry.ModelType)} does not match TModel {TypeNameFormatter.DisplayName(typeof(TModel))}. The dispatcher should fan out to CollectiveEventApplier<{TypeNameFormatter.ForLog(entry.ModelType)}> instead.",
        nameof(entry));
    }

    // Validate: the resolver must handle the event's scope kind.
    if (resolver.ScopeKind != evt.Scope.ScopeKind) {
      throw new ArgumentException(
        $"Resolver.ScopeKind '{resolver.ScopeKind}' does not match the event's Scope.ScopeKind '{evt.Scope.ScopeKind}'. The DI dispatch should have routed to a different resolver.",
        nameof(resolver));
    }

    // Enter the resolver's ambient scope context for the duration of
    // Apply + adapter execution. Disposing restores prior context
    // regardless of whether the body threw.
    using var _ = resolver.EnterContext(evt.Scope);

    // Invoke the handler. The entry's Invoker is the AOT-clean static
    // lambda the source generator (Slice 5) emitted — typed casts only,
    // no reflection. The query context lets the handler's Where reference
    // sibling perspectives (translated to a correlated EXISTS by EF).
    var query = new EFCoreCollectiveQuery(dbContext);
    if (entry.Invoker(handlerInstance, evt, query) is not ICollectiveSpec<TModel> spec) {
      throw new InvalidOperationException(
        $"Handler {TypeNameFormatter.DisplayName(entry.HandlerType)}.{entry.MethodName} returned null or a non-{nameof(ICollectiveSpec<>)}<{TypeNameFormatter.ForLog(typeof(TModel))}> instance. The generator's Invoker shape is broken or the handler is misconfigured.");
    }

    // Resolve the apply-hook plan (store columns incl. the default updated_at/version stamping, model-field
    // setters, and cohort-WHERE modifiers) once for this apply. One ApplyTimestamp is shared across every batch.
    var hookPlan = CollectiveApplyHookPlanner.ResolveForEvent<TModel>(hookRegistry, evt);

    // Compose the effective WHERE. The resolver's scope envelope is ALWAYS computed and always binds (D0
    // safety on shared multi-tenant tables): Framework AND-composes it with the optional handler Where —
    // Custom AND-composes it with the mandatory handler cohort Where. A hook can refine (AndWhere) or replace
    // (ReplaceWhere) the handler cohort, but the scope envelope still binds — a hook never escapes its scope.
    var scopeFilter = resolver.ScopeFilter<TModel>(evt.Scope);
    var effectiveWhere = CollectiveWhereComposer.Compose(entry.ScopeHandling, scopeFilter, hookPlan.ComposeCohort(spec.Where));

    // A stable identity for the scope (includes the tenant), so the per-(table,scope) advisory lock serializes
    // same-scope applies while letting disjoint scopes run concurrently. The record ToString() is
    // compiler-generated (AOT-safe, no reflection) and carries the scope's members (e.g. TenantId).
    // The scope's identity, not its kind. ToString() is the kind, so this line once read
    // "tenant:tenant" for every tenant and put them all on one lock per table.
    var scopeKey = evt.Scope.ScopeIdentity;

    // #3028 addendum A.3: the options this apply runs with, resolved once, field by field (the spec's per-apply options,
    // then the handler's attribute, then the consumer's defaults), and recorded on the apply. The batch size and timeout
    // come from the same resolution; SerializeApplies and the lock waits stay global (D4 safety).
    var resolved = options.Resolve(entry, spec.Options);
    var effectiveOptions = options with { BatchSize = resolved.BatchSize, StatementTimeoutSeconds = resolved.StatementTimeoutSeconds };

    return await EFCoreCollectiveAdapter<TModel>.ExecuteAsync(
      dbContext,
      spec,
      effectiveWhere,
      hookPlan,
      effectiveOptions,
      scopeKey,
      collectiveEventId,
      entry.EntryKey,
      recording: CollectiveApplyRecording.Of(evt, resolved),
      onBatchApplied: onBatchApplied,
      cancellationToken: cancellationToken).ConfigureAwait(false);
  }
  /// <summary>
  /// The fingerprints of the predicate and the <c>SET</c> list <see cref="ApplyAsync"/> would record for
  /// <paramref name="evt"/> today (#3028 addendum A.5): the handler invoked, the hooks resolved and the cohort composed as
  /// the apply composes them, rendered by <see cref="EFCoreCollectiveAdapter{TModel}.FingerprintsAsync"/>, nothing run.
  /// </summary>
  /// <param name="entry">The handler's apply entry.</param>
  /// <param name="handlerInstance">The handler.</param>
  /// <param name="evt">The stored collective.</param>
  /// <param name="resolver">The resolver of the collective's scope kind.</param>
  /// <param name="dbContext">The context that holds the perspective table.</param>
  /// <param name="hookRegistry">The apply hooks, or null for none.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The fingerprints, or null when the handler returns no spec of this model.</returns>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs:TheRenderedFingerprints_EqualTheOnesTheApplyRecordedAsync</tests>
  public static async Task<CollectiveSpecFingerprints?> FingerprintAsync(
      CollectiveApplyEntry entry, object handlerInstance, ICollectiveEvent evt, ICollectiveScopeResolver resolver, DbContext dbContext,
      CollectiveApplyHookRegistry? hookRegistry = null, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(handlerInstance);
    ArgumentNullException.ThrowIfNull(evt);
    ArgumentNullException.ThrowIfNull(resolver);
    ArgumentNullException.ThrowIfNull(dbContext);
    using var _ = resolver.EnterContext(evt.Scope);
    if (entry.Invoker(handlerInstance, evt, new EFCoreCollectiveQuery(dbContext)) is not ICollectiveSpec<TModel> spec) {
      return null;
    }
    var hookPlan = CollectiveApplyHookPlanner.ResolveForEvent<TModel>(hookRegistry, evt);
    var effectiveWhere = CollectiveWhereComposer.Compose(
      entry.ScopeHandling, resolver.ScopeFilter<TModel>(evt.Scope), hookPlan.ComposeCohort(spec.Where));
    return await EFCoreCollectiveAdapter<TModel>.FingerprintsAsync(dbContext, spec, effectiveWhere, hookPlan, cancellationToken)
      .ConfigureAwait(false);
  }
}
