// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// ORM-neutral description of the mutation a collective-events
/// perspective wants applied to its projection. The spec carries a
/// LINQ expression tree (<see cref="Setters"/>) that driver-specific
/// adapters translate to their native execution shape: EF Core's
/// <c>ExecuteUpdateAsync</c> with <c>SetPropertyCalls</c> on the EF
/// adapter, <c>jsonb_set</c> SQL on the Dapper adapter.
/// </summary>
/// <remarks>
/// <para>
/// The spec describes the MUTATION ONLY. The WHERE clause that gates
/// the SQL UPDATE is composed by the framework from three sources:
/// </para>
/// <list type="number">
///   <item><description><see cref="Whizbang.Core.Messaging.ICollectiveEvent.Scope"/> → resolver's <c>ScopeFilter</c> (outer scope envelope)</description></item>
///   <item><description><see cref="Whizbang.Core.Messaging.ICollectiveEvent.MatchedStreamIds"/> → id-membership clause (<c>id = ANY(...)</c>)</description></item>
///   <item><description>The perspective's spec → set clauses (this property)</description></item>
/// </list>
/// <para>
/// Perspectives opting into <c>ScopeHandling = Custom</c> via the
/// <see cref="CollectiveApplyForAttribute"/> take over WHERE composition
/// themselves — see the attribute's docs.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveSpecContractTests.cs:ICollectiveSpec_Setters_IsLinqExpressionTreeAsync</tests>
public interface ICollectiveSpec<TModel> : ICollectiveSpecSetters where TModel : class {
  /// <summary>
  /// The LINQ expression tree describing the set of property assignments
  /// the SQL UPDATE should perform. Adapters walk this with
  /// <see cref="ExpressionVisitor"/> and emit driver-specific SQL — no
  /// runtime reflection, AOT-clean by construction.
  /// </summary>
  Expression<Action<ICollectiveSetters<TModel>>> Setters { get; }

  /// <inheritdoc />
  LambdaExpression ICollectiveSpecSetters.UntypedSetters => Setters;

  /// <inheritdoc/>
  CollectiveApplyOptions ICollectiveSpecSetters.UntypedOptions => Options;

  /// <inheritdoc/>
  LambdaExpression? ICollectiveSpecSetters.UntypedWhere => Where;

  /// <summary>
  /// Optional per-model WHERE projection. When non-null, the handler — which knows its own model — shapes
  /// the cohort onto its own columns (e.g. <c>r =&gt; statuses.Contains(r.Data.Status)</c>), letting the
  /// SAME persisted collective event project differently across models and across services.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Composition is governed by the handler's <see cref="CollectiveScopeHandling"/> (see
  /// <see cref="CollectiveWhereComposer"/>):
  /// </para>
  /// <list type="bullet">
  ///   <item><description><see cref="CollectiveScopeHandling.Framework"/> (default): the resolver's scope
  ///     filter is AND-ed with this <c>Where</c> — the scope envelope still binds, the handler refines.</description></item>
  ///   <item><description><see cref="CollectiveScopeHandling.Custom"/>: this <c>Where</c> is the entire
  ///     predicate — the handler owns the WHERE, and a null here is a misconfiguration.</description></item>
  /// </list>
  /// <para>
  /// Defaults to <c>null</c> (a default interface member) so the common "set columns, framework scopes by
  /// tenant" handler stays a one-liner and existing Setters-only specs are unaffected.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveWhereComposerTests.cs:Framework_WithHandlerWhere_AndsScopeAndHandlerAsync</tests>
  Expression<Func<PerspectiveRow<TModel>, bool>>? Where => null;

  /// <summary>
  /// This apply's options (#3028 addendum A.2): what it does with records that are not plain live records, and its batch
  /// size and timeout, where it differs from the handler and the consumer's defaults. Inherits everything by default.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  CollectiveApplyOptions Options => CollectiveApplyOptions.Inherit;
}

/// <summary>
/// A collective spec's setters without its model type, for the framework code that reads which properties a spec
/// assigns (<see cref="CollectiveChangedProperties"/>) while holding the spec as an object. Every
/// <see cref="ICollectiveSpec{TModel}"/> provides it; nothing implements it directly.
/// </summary>
/// <docs>fundamentals/messages/message-tags#changed-properties</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveChangedPropertiesTests.cs:AnySpec_ExposesItsSettersUntypedAsync</tests>
public interface ICollectiveSpecSetters {
  /// <summary>The spec's <see cref="ICollectiveSpec{TModel}.Setters"/>.</summary>
  LambdaExpression UntypedSetters { get; }

  /// <summary>
  /// The spec's per-apply options, for a caller that holds the spec untyped (#3028 addendum A.5: a replay compares the
  /// options an apply recorded with the ones its handler resolves today). Inherit everything unless the spec sets them.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs</tests>
  CollectiveApplyOptions UntypedOptions => CollectiveApplyOptions.Inherit;

  /// <summary>
  /// The spec's cohort predicate, for a caller that holds the spec untyped (#3028 addendum A.6: a recapture refuses an apply
  /// whose predicate reads a sibling model). Null when the spec has none.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
  LambdaExpression? UntypedWhere => null;
}
