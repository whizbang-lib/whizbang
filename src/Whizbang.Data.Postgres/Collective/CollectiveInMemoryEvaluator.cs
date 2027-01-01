// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// In-memory twin of the collective SQL apply path. During a perspective replay/rebuild a stream is folded
/// row-by-row in memory (see the generated perspective runner), so a collective event that mutated that row
/// must be re-applied against the single in-memory model — not as a set-based SQL UPDATE. This evaluator does
/// exactly that: it evaluates the spec's <see cref="ICollectiveSpec{TModel}.Where"/> against the one row and,
/// when it matches, applies the spec's <see cref="ICollectiveSpec{TModel}.Setters"/> to the model instance.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Parity with SQL.</strong> The live path compiles the same <see cref="ICollectiveSpec{TModel}"/> to a
/// <c>jsonb_set</c> UPDATE; this path compiles it to in-memory mutations. Both read the row's <em>pre-apply</em>
/// state for computed values (SQL because every <c>jsonb_set</c> in one statement references the original
/// <c>data</c>; this evaluator because writes are deferred until every setter's value has been computed).
/// </para>
/// <para>
/// <strong>Why self-referential only.</strong> A single-stream fold has just the one row — no sibling
/// perspective rows — so a spec whose <c>Where</c> queries <see cref="ICollectiveQuery"/> can't be evaluated
/// here. That is prohibited at compile time by <c>WHIZ106</c> (the collective-apply purity analyzer), so every
/// spec that reaches this evaluator depends only on the row's own state and the event's static payload.
/// </para>
/// <para>
/// <strong>AOT.</strong> Uses <see cref="Expression{TDelegate}.Compile()"/> and reflection
/// <see cref="PropertyInfo.SetValue(object, object)"/> — the same reflection tradeoff the driver SQL compilers
/// already accept (suppressed below). Replay/rebuild is an operational path, not the AOT-published hot path.
/// </para>
/// </remarks>
/// <typeparam name="TModel">The perspective model the collective event mutates.</typeparam>
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode", Justification = "Collective in-memory replay accepts the same reflection tradeoff as the driver SQL compilers; used on the rebuild/replay path, not the AOT-published hot path.")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Collective in-memory replay compiles the spec's expression trees, matching the existing collective SQL-compiler tradeoff; rebuild/replay path only.")]
[SuppressMessage("Trimming", "IL2075:UnrecognizedReflectionPattern", Justification = "Property is recovered from the selector's compile-time MemberExpression metadata, not a string lookup.")]
[SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Matches the Whizbang collective compiler pattern of generic-over-TModel static helpers (DapperCollectiveSpecCompiler, EFCoreCollectiveAdapter).")]
public static class CollectiveInMemoryEvaluator<TModel> where TModel : class {
  /// <summary>
  /// Whether the single row identified by <paramref name="id"/> with data <paramref name="current"/> is in the
  /// spec's cohort. A null <c>Where</c> means "no per-row refinement" (tenant scope is enforced upstream by only
  /// folding in-scope collective events), so it matches.
  /// </summary>
  public static bool Matches(ICollectiveSpec<TModel> spec, Guid id, TModel current) {
    ArgumentNullException.ThrowIfNull(spec);
    ArgumentNullException.ThrowIfNull(current);

    if (spec.Where is null) {
      return true;
    }

    var predicate = spec.Where.Compile();
    return predicate(_row(id, current));
  }

  /// <summary>
  /// Applies the spec's setters to <paramref name="current"/> in place and returns it. Computed setters are
  /// evaluated against the pre-apply state (writes are deferred until all values are computed), matching the
  /// SQL path where every <c>jsonb_set</c> reads the original <c>data</c>.
  /// </summary>
  public static TModel Apply(ICollectiveSpec<TModel> spec, TModel current) {
    ArgumentNullException.ThrowIfNull(spec);
    ArgumentNullException.ThrowIfNull(current);

    var setters = new InMemorySetters(current);
    spec.Setters.Compile().Invoke(setters);
    setters.Flush();
    return current;
  }

  /// <summary>
  /// Compiles <paramref name="spec"/> once, for every row a replay folds its collective into (#3048): the predicate now,
  /// and the setters at the first row in the cohort. Compiling costs far more than running, and a replay folds each
  /// collective into every row it replays, so <see cref="Matches"/> and <see cref="Apply"/> compiling per row cost about
  /// 657 microseconds per (row, collective).
  /// </summary>
  /// <remarks>
  /// <para>
  /// The setters are compiled with the values they read from the event lifted out: each row hands its own spec, built
  /// from its own copy of the event, and the compiled setters run with that spec's values. So rows never share a value
  /// the event carries (a list, an element), which a later apply of one row could change under another. A selector, and
  /// a computed setter's expression, is kept from the first spec: it reads the row, and the event's values only through
  /// its own closure, which names the same event.
  /// </para>
  /// <para>
  /// A spec whose every value is immutable (<see cref="CollectiveSetterValues.AreImmutable{TModel}"/>) has nothing a row
  /// could change under another, so its values are taken from the first spec and every row in the cohort folds them: the
  /// handler is not asked to build the spec again (#3055), which is most of what a row in the cohort costs.
  /// </para>
  /// </remarks>
  /// <param name="spec">The spec a <c>[CollectiveApplyFor]</c> handler or a fan-out built for the collective.</param>
  /// <returns>The compiled spec.</returns>
  /// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:EachRow_GetsItsOwnCopyOfTheEventsValues_NeverOneSharedThroughTheCacheAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveSettingOnlyImmutableValues_IsBuiltOnce_AndItsValuesFoldEveryRowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveMixingAnImmutableAndAMutableValue_StillGivesEachRowItsOwnCopyAsync</tests>
  internal static CompiledSpec Compile(ICollectiveSpec<TModel> spec) => new(spec);

  /// <summary>
  /// A spec compiled once, folded into each row with that row's own values (#3048), or, when every value it sets is
  /// immutable, with the values of the spec it was compiled from (#3055).
  /// </summary>
  internal sealed class CompiledSpec : ICompiledCollectiveApply {
    private readonly Func<PerspectiveRow<TModel>, bool>? _where;
    // The first spec's setters and the values they read, when every value is immutable: every row folds these.
    private readonly (Expression<Action<ICollectiveSetters<TModel>>> Setters, object?[] Values)? _shared;
    // Compiled at the first row in the cohort; two rows racing to it compile the same setters, and either is kept.
    private CompiledSetters? _setters;

    internal CompiledSpec(ICollectiveSpec<TModel> spec) {
      ArgumentNullException.ThrowIfNull(spec);
      _where = spec.Where?.Compile();
      if (CollectiveSetterValues.AreImmutable(spec.Setters)) {
        var constants = new Constants(null);
        constants.Visit(spec.Setters.Body);
        _shared = (spec.Setters, [.. constants.Values]);
      }
    }

    /// <inheritdoc/>
    public bool SharesValues => _shared is not null;

    public bool InCohort(object currentModel, Guid streamId) => _where is null || _where(_row(streamId, (TModel)currentModel));

    /// <inheritdoc/>
    public object ApplyToRow(Func<object> spec, object currentModel, Guid streamId) {
      var model = (TModel)currentModel;
      return _where is not null && !_where(_row(streamId, model)) ? model : ApplySetters(spec, model);
    }

    /// <inheritdoc/>
    public object ApplySetters(Func<object> spec, object currentModel) {
      var model = (TModel)currentModel;
      if (_shared is { } shared) {
        _setters ??= new CompiledSetters(shared.Setters);
        return _setters.Write(shared.Values, model);
      }
      var setters = ((ICollectiveSpec<TModel>)spec()).Setters;
      _setters ??= new CompiledSetters(setters);
      return _setters.Write(setters, model);
    }
  }

  /// <summary>
  /// A spec's setters compiled with every constant outside a quoted lambda read from an array instead, so one compiled
  /// delegate runs any spec of the same shape with that spec's own values.
  /// </summary>
  private sealed class CompiledSetters {
    private readonly Action<ICollectiveSetters<TModel>, object?[]> _apply;
    private readonly List<Type> _shape;

    public CompiledSetters(Expression<Action<ICollectiveSetters<TModel>>> setters) {
      var values = Expression.Parameter(typeof(object?[]), "values");
      var lifted = new Constants(values);
      var body = lifted.Visit(setters.Body);
      _apply = Expression.Lambda<Action<ICollectiveSetters<TModel>, object?[]>>(body, setters.Parameters[0], values).Compile();
      _shape = lifted.Types;
    }

    // A spec of another shape (a handler that built a different one for the same event, which no pure handler does) is
    // applied as it is, compiled for this row alone.
    public TModel Write(Expression<Action<ICollectiveSetters<TModel>>> setters, TModel current) {
      var constants = new Constants(null);
      constants.Visit(setters.Body);
      if (constants.Types.SequenceEqual(_shape)) {
        return Write([.. constants.Values], current);
      }
      var writes = new InMemorySetters(current);
      setters.Compile().Invoke(writes);
      writes.Flush();
      return current;
    }

    // Runs the compiled setters with values read, in visit order, from a spec of this shape.
    public TModel Write(object?[] values, TModel current) {
      var writes = new InMemorySetters(current);
      _apply(writes, values);
      writes.Flush();
      return current;
    }
  }

  /// <summary>
  /// Reads the constants of a setters body in visit order, outside quoted lambdas (a selector or a computed setter, which
  /// the compiled setters keep as they are), and, given an array, replaces each with a read of its slot.
  /// </summary>
  private sealed class Constants(ParameterExpression? values) : ExpressionVisitor {
    public List<Type> Types { get; } = [];
    public List<object?> Values { get; } = [];

    protected override Expression VisitConstant(ConstantExpression node) {
      Types.Add(node.Type);
      Values.Add(node.Value);
      return values is null
        ? node
        : Expression.Convert(Expression.ArrayIndex(values, Expression.Constant(Types.Count - 1)), node.Type);
    }

    protected override Expression VisitUnary(UnaryExpression node) =>
      node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node);
  }

  // Each fan-out key selector compiled once; weak, so a selector no entry holds any more takes its delegate with it.
  private static readonly ConditionalWeakTable<LambdaExpression, Func<TModel, object?>> _keyReaders = [];

  /// <summary>
  /// The value of the key a fan-out targets rows by (#2621), read from <paramref name="current"/> through the generated
  /// selector (<see cref="PerspectiveFanOutEntry.KeySelector"/>), compiled once per selector.
  /// </summary>
  /// <param name="keySelector">The fan-out's key selector over <typeparamref name="TModel"/>.</param>
  /// <param name="current">The single in-memory row.</param>
  /// <returns>The key's value, boxed.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:FanOutKeyOf_IsTheStreamTheKeyHolds_AStronglyTypedIdByItsGuidAsync</tests>
  public static object? ReadKey(LambdaExpression keySelector, TModel current) {
    ArgumentNullException.ThrowIfNull(keySelector);
    ArgumentNullException.ThrowIfNull(current);
    return _keyReaders.GetValue(keySelector, static selector => ((Expression<Func<TModel, object?>>)selector).Compile())(current);
  }

  // A PerspectiveRow wrapping the single in-memory model. Only Id/Data are meaningful to a self-referential
  // Where; the remaining required members are filled with defaults (they never appear in a replay-safe predicate).
  private static PerspectiveRow<TModel> _row(Guid id, TModel data) => new() {
    Id = id,
    Data = data,
    Metadata = new PerspectiveMetadata(),
    Scope = new PerspectiveScope(),
    CreatedAt = default,
    UpdatedAt = default,
    Version = 0,
  };

  /// <summary>
  /// In-memory realization of <see cref="ICollectiveSetters{TModel}"/>. Each <c>SetProperty</c> resolves the
  /// value <em>now</em> (constant, or computed against the pre-apply model) and defers the actual write to
  /// <see cref="Flush"/>, so every computed value reads the original state — matching the SQL path.
  /// </summary>
  private sealed class InMemorySetters(TModel original) : ICollectiveSetters<TModel> {
    // Key is set for a key inside a jsonb physical column (m => m.Settings.Theme): Property is the column's model
    // property, and only that one member of its value is written.
    private readonly List<(PropertyInfo Property, PropertyInfo? Key, object? Value)> _writes = [];

    public ICollectiveSetters<TModel> SetProperty<TProp>(
        Expression<Func<TModel, TProp>> selector, TProp value) {
      if (CollectivePhysicalColumns.TryJsonbKey(typeof(TModel), selector) is { } nested) {
        _writes.Add((nested.Root, nested.Key, value));
        return this;
      }
      _writes.Add((_property(selector), null, value));
      return this;
    }

    public ICollectiveSetters<TModel> SetProperty<TProp>(
        Expression<Func<TModel, TProp>> selector, Expression<Func<TModel, TProp>> computed) {
      if (CollectivePhysicalColumns.TryJsonbKey(typeof(TModel), selector) is not null) {
        throw new NotSupportedException(
          $"CollectiveInMemoryEvaluator<{TypeNameFormatter.ForLog(typeof(TModel))}> sets a key inside a jsonb column only to a value, not a computed expression, as the live apply does.");
      }
      var value = _compiled(computed).Invoke(original);
      _writes.Add((_property(selector), null, value));
      return this;
    }

    // Replace the element with the same key where it stands, or append it — the SQL path's semantics. The new
    // list is built now and written at Flush, like every other setter here. A null
    // list is created; a list that is not writable in place is replaced with a writable copy.
    public ICollectiveSetters<TModel> UpsertElement<TElement, TKey>(
        Expression<Func<TModel, IEnumerable<TElement>?>> collection,
        Expression<Func<TElement, TKey>> key,
        TElement element) {
      var property = _property(collection);
      if (!property.PropertyType.IsAssignableFrom(typeof(List<TElement>))) {
        throw new NotSupportedException(
          $"CollectiveInMemoryEvaluator<{TypeNameFormatter.ForLog(typeof(TModel))}> can upsert into {property.Name} only when a List<{TypeNameFormatter.ForLog(typeof(TElement))}> can be assigned to it.");
      }
      var keyOf = _compiled(key);
      var target = keyOf(element);
      // Start from this spec's own earlier write to the property, if any, so upserts on one list compose in
      // call order as they do in SQL; otherwise from the pre-apply state.
      var pending = _writes.FindLastIndex(w => w.Property == property && w.Key is null);
      var list = new List<TElement>(pending >= 0
        ? (IEnumerable<TElement>?)_writes[pending].Value ?? []
        : _compiled(collection).Invoke(original) ?? []);
      var index = list.FindIndex(e => EqualityComparer<TKey>.Default.Equals(keyOf(e), target));
      if (index >= 0) {
        list[index] = element;
      } else {
        list.Add(element);
      }
      _writes.Add((property, null, list));
      return this;
    }

    // Writes in call order, as the SQL composes them. A key inside a jsonb column is set on the property's current
    // value, so it lands on a value an earlier setter of this spec assigned. A null value is left null: the live
    // jsonb_set over a column holding no object changes nothing. A struct value is a boxed copy, so it is written
    // back to the property once its member is set.
    public void Flush() {
      foreach (var (property, key, value) in _writes) {
        if (key is null) {
          property.SetValue(original, value);
          continue;
        }
        if (property.GetValue(original) is not { } container) {
          continue;
        }
        key.SetValue(container, value);
        if (property.PropertyType.IsValueType) {
          property.SetValue(original, container);
        }
      }
    }

    // A selector or computed expression compiled once per instance: the compiled setters of a replay (#3048) hand every
    // row the same quoted lambdas. Weak, so an expression no spec holds any more takes its delegate with it.
    private static readonly ConditionalWeakTable<LambdaExpression, Delegate> _delegates = [];

    private static TDelegate _compiled<TDelegate>(Expression<TDelegate> lambda) where TDelegate : Delegate =>
      (TDelegate)_delegates.GetValue(lambda, static l => l.Compile());

    private static PropertyInfo _property<TProp>(Expression<Func<TModel, TProp>> selector) {
      var body = selector.Body;
      while (body is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
        body = convert.Operand;
      }
      if (body is MemberExpression { Expression: ParameterExpression, Member: PropertyInfo prop }) {
        return prop;
      }
      throw new NotSupportedException(
        $"CollectiveInMemoryEvaluator<{TypeNameFormatter.ForLog(typeof(TModel))}> only supports scalar top-level property selectors " +
        "(o => o.PropertyName), or one key inside a jsonb physical column (o => o.Column.Key). Other nested paths, " +
        "indexed access, or computed selectors are not replayable in-memory.");
    }
  }
}
