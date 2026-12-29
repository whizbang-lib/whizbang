// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Rewrites an equality over a perspective's JSON member into a containment marker, so the compiled
/// SQL can be answered from the GIN index on the data column rather than by reading every row.
/// </summary>
/// <remarks>
/// <para>
/// Runs after <see cref="PhysicalFieldExpressionVisitor"/>, which is what keeps promoted fields out
/// of its way: by the time this sees the tree, a physical field is already an
/// <c>EF.Property</c> call over a real column and no longer looks like a JSON member.
/// </para>
/// <para>
/// <strong>What is deliberately left alone.</strong> Containment is not equality, and the places the
/// two disagree are the places this stands down:
/// </para>
/// <list type="bullet">
/// <item>A comparison against a null written into the query. An extraction reads a missing key as SQL
/// NULL, while containment of an explicit JSON null does not match a key that is absent, so a row
/// written before the property existed would answer differently. A null that arrives as a parameter
/// cannot be recognized here, because the value is no longer in the tree by the time this runs; that
/// case keeps the containment test and carries a guard that restores the extraction's answer when the
/// value turns out to be null.</item>
/// <item>Anything but equality. Ranges, ordering and pattern matching cannot be expressed as
/// containment at all.</item>
/// <item>Members reached through a collection, where containment means subset rather than equality. A list member's own
/// membership test, <c>r.Data.Tags.Contains(tag)</c>, is reshaped after translation instead, where the provider has built
/// it with the element's mapping (<see cref="Containment.ContainmentSqlRewriter"/>, #3318).</item>
/// <item>A comparison anywhere but a filter. In a projection or an ordering the comparison's own
/// value is surfaced, and an absent key reads as null from an extraction and as false from a
/// containment test; inside a filter both exclude the row, so the difference cannot be observed.</item>
/// <item>Types whose serialized text and PostgreSQL's generated text are not guaranteed to agree,
/// which is every date and time type, enumerations, and binary floating point.</item>
/// </list>
/// <para>
/// The rewrite also stands down entirely when <see cref="JsonbContainmentSwitch"/> is off, when the
/// model has not registered the translations, or when
/// <see cref="ProviderCapabilities.ContainmentRewriteRequired"/> becomes false because a future
/// provider does this itself.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/JsonbContainmentSqlMatrixTests.cs</tests>
/// <param name="model">The model being queried, or null to stand down.</param>
public sealed class JsonbContainmentRewriter(IModel? model) : ExpressionVisitor {
  private readonly IModel? _model = model;

  private bool _enabled =>
    _model is not null
    // Asks whether this mechanism in particular is selected, not merely whether some mechanism is.
    // Both acting would compile a filter twice.
    && JsonbContainmentSwitch.RewritesExpressionTree
    && ProviderCapabilities.ContainmentRewriteRequired
    && JsonbContainmentModelExtensions.IsOptedIn(_model);

  private int _negationDepth;
  private int _predicateDepth;

  /// <summary>
  /// The properties of a perspective row that are stored as one JSON document.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Each can carry a GIN index built by the perspective's schema pass, and containment is the only
  /// shape any of those indexes can answer. Scope always has one. Data has one unless the model
  /// declares <c>[PerspectiveQueries(MatchOnAnyField = false)]</c>, and metadata only with
  /// <c>MatchOnMetadata = true</c>; WHIZ307 reports a filter here that the declaration leaves
  /// without one. The rewrite used to name <c>Data</c> alone, so a filter on the other two compiled
  /// to an extraction: the index was built, maintained on every applied event, and never read. Scope
  /// is the one that matters, because tenant isolation filters on it on every perspective read.
  /// </para>
  /// <para>
  /// Naming the three rather than accepting any complex property keeps the rewrite to documents the
  /// framework owns the shape of. A consumer's own nested object inside <c>Data</c> is reached
  /// through <c>Data</c> and needs no entry here.
  /// </para>
  /// </remarks>
  private static readonly string[] _documentRoots = [
    nameof(PerspectiveRow<>.Data),
    nameof(PerspectiveRow<>.Metadata),
    nameof(PerspectiveRow<>.Scope),
  ];

  /// <summary>Whether <paramref name="name"/> is one of the row's JSON documents.</summary>
  private static bool _isDocumentRoot(string name) =>
    Array.IndexOf(_documentRoots, name) >= 0;

  /// <summary>
  /// The operators whose lambda argument decides which rows survive. Only inside one of these is a
  /// comparison a filter, and only there do an extraction and a containment test agree.
  /// </summary>
  /// <remarks>
  /// Matched by name, because the same names arrive from <c>Queryable</c>, <c>Enumerable</c> and
  /// Entity Framework's asynchronous extensions. Projection and ordering operators are deliberately
  /// absent: those surface the comparison's own value, and for a key that is absent an extraction
  /// yields null where containment yields false. In a filter both exclude the row, so the difference
  /// cannot be observed; in a projection or an ordering it can.
  /// </remarks>
  internal static readonly HashSet<string> PredicateOperators = new(StringComparer.Ordinal) {
    "Where", "Any", "All", "Count", "LongCount", "TakeWhile", "SkipWhile",
    "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault",
  };

  /// <summary>
  /// Enters a predicate scope for the lambda arguments of a filtering operator.
  /// </summary>
  /// <param name="node">The call being visited.</param>
  /// <returns>The visited node.</returns>
  protected override Expression VisitMethodCall(MethodCallExpression node) {
    ArgumentNullException.ThrowIfNull(node);

    var name = node.Method.Name;
    if (name.EndsWith("Async", StringComparison.Ordinal)) {
      name = name[..^"Async".Length];
    }

    if (!PredicateOperators.Contains(name) || node.Arguments.Count < 2) {
      // Not a filtering operator. Inside one, an Equals call is the same comparison as == and is
      // rewritten the same way; outside one, nothing here applies.
      if (_enabled && _predicateDepth > 0 && _negationDepth == 0) {
        if (_tryRewriteEquals(node, out var asEquality)) {
          return asEquality;
        }

        if (_tryRewriteContains(node, out var asMembership)) {
          return asMembership;
        }
      }

      return base.VisitMethodCall(node);
    }

    // The source is not a predicate; the arguments after it are.
    var source = Visit(node.Arguments[0]);
    var arguments = new Expression[node.Arguments.Count];
    arguments[0] = source;

    _predicateDepth++;
    try {
      for (var i = 1; i < node.Arguments.Count; i++) {
        arguments[i] = Visit(node.Arguments[i]);
      }
    } finally {
      _predicateDepth--;
    }

    return node.Update(Visit(node.Object), arguments);
  }

  /// <summary>
  /// Tracks negation, because that is where the two forms stop agreeing.
  /// </summary>
  /// <remarks>
  /// An extraction of a key that is absent is SQL NULL, so the comparison is NULL and the row is
  /// excluded from a filter. Containment of the same absent key is false, and a filter excludes it
  /// too, which is why the rewrite is safe in a positive position. Under <c>NOT</c> the two diverge:
  /// <c>NOT NULL</c> is NULL and still excludes, while <c>NOT false</c> is true and includes. So a
  /// negated comparison keeps the extraction form.
  /// </remarks>
  /// <param name="node">The unary node being visited.</param>
  /// <returns>The visited node.</returns>
  protected override Expression VisitUnary(UnaryExpression node) {
    ArgumentNullException.ThrowIfNull(node);

    if (node.NodeType != ExpressionType.Not) {
      return base.VisitUnary(node);
    }

    _negationDepth++;
    try {
      return base.VisitUnary(node);
    } finally {
      _negationDepth--;
    }
  }

  /// <inheritdoc/>
  protected override Expression VisitBinary(BinaryExpression node) {
    ArgumentNullException.ThrowIfNull(node);

    if (node.NodeType != ExpressionType.Equal || !_enabled || _negationDepth > 0 || _predicateDepth == 0) {
      return base.VisitBinary(node);
    }

    var left = _stripConverts(node.Left);
    var right = _stripConverts(node.Right);

    // Either side may hold the member; the other must be a value.
    if (_tryRewrite(node, left, right, out var rewritten) || _tryRewrite(node, right, left, out rewritten)) {
      return rewritten;
    }

    return base.VisitBinary(node);
  }

  /// <summary>
  /// Treats an <c>Equals</c> call as the equality it is.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Covers the instance form <c>member.Equals(value)</c>, the static <c>string.Equals(a, b)</c> and
  /// the static <c>object.Equals(a, b)</c>, with either operand holding the member. These compile to
  /// the same comparison as <c>==</c>, so leaving them out would cost an index for nothing but the
  /// node type.
  /// </para>
  /// </remarks>
  private bool _tryRewriteEquals(MethodCallExpression node, out Expression rewritten) {
    rewritten = Expression.Empty();

    if (!string.Equals(node.Method.Name, nameof(object.Equals), StringComparison.Ordinal)
        || node.Type != typeof(bool)) {
      return false;
    }

    if (!_operandsOf(node, out var first, out var second)) {
      return false;
    }

    var left = _stripConverts(first);
    var right = _stripConverts(second);

    return _tryRewrite(node, left, right, out rewritten) || _tryRewrite(node, right, left, out rewritten);
  }

  /// <summary>
  /// The two operands of an <c>Equals</c> call, when the call is one whose comparison containment
  /// actually performs.
  /// </summary>
  /// <remarks>
  /// A <see cref="StringComparison"/> argument is honored rather than ignored: only
  /// <see cref="StringComparison.Ordinal"/> is the comparison containment performs. Anything
  /// case-insensitive or culture-aware is a different question and keeps the extraction form.
  /// </remarks>
  /// <param name="node">The call being inspected.</param>
  /// <param name="first">The first operand.</param>
  /// <param name="second">The second operand.</param>
  /// <returns>Whether the call is one of the shapes this understands.</returns>
  private static bool _operandsOf(MethodCallExpression node, out Expression first, out Expression second) {
    first = node;
    second = node;

    Expression? comparison;

    if (node.Object is not null) {
      if (node.Arguments.Count is < 1 or > 2) {
        return false;
      }

      first = node.Object;
      second = node.Arguments[0];
      comparison = node.Arguments.Count == 2 ? node.Arguments[1] : null;
    } else {
      if (node.Arguments.Count is < 2 or > 3) {
        return false;
      }

      first = node.Arguments[0];
      second = node.Arguments[1];
      comparison = node.Arguments.Count == 3 ? node.Arguments[2] : null;
    }

    return comparison is null or ConstantExpression { Value: StringComparison.Ordinal };
  }

  /// <summary>
  /// Turns "this field is any of these values" into a containment test against a set of documents.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Covers both spellings, <c>values.Contains(member)</c> as an instance call on a list and
  /// <c>Enumerable.Contains(values, member)</c> as a static one. The candidate collection is
  /// normalized to an array, which Entity Framework evaluates while extracting parameters because
  /// the subtree reads nothing from the row.
  /// </para>
  /// <para>
  /// Only a top-level member qualifies. The helper builds single-key documents and a nested path
  /// would need one nested document per candidate, which cannot be produced without a subquery. A
  /// nested member keeps the extraction form, which is correct and unindexed.
  /// </para>
  /// </remarks>
  private bool _tryRewriteContains(MethodCallExpression node, out Expression rewritten) {
    rewritten = Expression.Empty();

    if (!string.Equals(node.Method.Name, "Contains", StringComparison.Ordinal) || node.Type != typeof(bool)) {
      return false;
    }

    Expression collection;
    Expression member;

    if (node.Object is not null && node.Arguments.Count == 1) {
      collection = node.Object;
      member = node.Arguments[0];
    } else if (node.Object is null && node.Arguments.Count == 2) {
      // An array's Contains under C# 14 is over a span of the array: the array is the candidates.
      collection = SpanContains.Candidates(node.Arguments[0]);
      member = node.Arguments[1];
    } else {
      return false;
    }

    member = _stripConverts(member);

    if (member is not MemberExpression m || !_isJsonMember(m) || !_isTopLevel(m)) {
      return false;
    }

    // The candidates have to be a value, not something read from the row being filtered.
    if (_referencesAQueryParameter(collection)) {
      return false;
    }

    // The collection arrives already parameterized, so it cannot be wrapped or converted: the
    // overload has to accept the shape as it stands. Arrays and lists are the two Npgsql maps to a
    // PostgreSQL array; anything else keeps the IN form, which is correct and unindexed.
    //
    // A field with an ordered index of its own stands down here exactly as it does for equality: its
    // btree answers "= ANY" directly, and rewriting would send the planner to the whole-document
    // index instead, which a model declaring [PerspectiveQueries(MatchOnAnyField = false)] does not
    // have at all. Before this, an "in" filter on an indexed field of such a model read every row.
    var overload = JsonbContainment.SetOverloadFor(m.Type, collection.Type);
    if (overload is null || _isValueConverted(m) || _hasOwnIndex(m)) {
      return false;
    }

    var elementType = overload.GetParameters()[0].ParameterType;
    var memberArgument = m.Type == elementType ? (Expression)m : Expression.Convert(m, elementType);
    rewritten = Expression.Call(overload, memberArgument, collection);
    return true;
  }

  /// <summary>
  /// Whether the member sits directly on the document rather than inside a nested object, which is
  /// the only depth the set-membership helper can express.
  /// </summary>
  /// <remarks>
  /// Written as one test of the node type rather than a switch over it. Only a member that
  /// <see cref="_isJsonMember"/> has already accepted reaches here, and that leaves exactly two
  /// shapes to the left of it: another member, which is top level only when it is the row's
  /// <c>Data</c>, or the range variable of a projected model. A third arm would be one nothing can
  /// take, so the second shape is the answer rather than another branch.
  /// </remarks>
  private static bool _isTopLevel(MemberExpression member) =>
    member.Expression is MemberExpression inner
      ? _isDocumentRoot(inner.Member.Name)
      : member.Expression is ParameterExpression;

  private bool _tryRewrite(
      Expression comparison, Expression candidateMember, Expression candidateValue, out Expression rewritten) {
    rewritten = Expression.Empty();

    if (candidateMember is not MemberExpression member || !_isJsonMember(member)) {
      return false;
    }

    // The other side has to be a value, not a second column or a computed member of the same row.
    if (_referencesAQueryParameter(candidateValue)) {
      return false;
    }

    // Comparing against a literal null is the one case where containment answers differently.
    if (candidateValue is ConstantExpression { Value: null }) {
      return false;
    }

    if (_strongIdTypeOf(member.Type) is { } idType) {
      return _tryRewriteStrongId(comparison, member, candidateValue, idType, out rewritten);
    }

    var overload = JsonbContainment.OverloadFor(member.Type);
    if (overload is null || _isValueConverted(member) || _hasOwnIndex(member)) {
      return false;
    }

    var parameterType = overload.GetParameters()[0].ParameterType;

    // A nullable member is compared through its underlying type. What a null value would have lost
    // in that conversion is restored by the guard below rather than by refusing the rewrite.
    var memberArgument = member.Type == parameterType ? member : (Expression)Expression.Convert(member, parameterType);
    var valueArgument = candidateValue.Type == parameterType
      ? candidateValue
      : Expression.Convert(candidateValue, parameterType);

    var containment = Expression.Call(overload, memberArgument, valueArgument);

    rewritten = _mayBeNull(candidateValue) ? _guardedAgainstNull(containment, comparison, candidateValue) : containment;
    return true;
  }

  /// <summary>The strongly-typed id a member holds, when its type (or its nullable's underlying type) is one.</summary>
  private static Type? _strongIdTypeOf(Type memberType) {
    var bare = Nullable.GetUnderlyingType(memberType) ?? memberType;
    return Whizbang.Core.WhizbangIdForms.TryGet(bare, out _) ? bare : null;
  }

  /// <summary>
  /// The containment test for an equality on a strongly-typed id inside a document (#2518), through the <see cref="Guid"/>
  /// overload: the id is stored as its UUID string, which is what the Guid's document holds.
  /// </summary>
  /// <remarks>
  /// The member reaches the overload unboxed through <see cref="object"/>, a conversion the translation removes around a
  /// JSON member, so the member keeps its column and path. The value is converted to its Guid by the id's own operator,
  /// on the client, where the query's parameters are evaluated; a null value is the guard's to answer.
  /// </remarks>
  private bool _tryRewriteStrongId(
      Expression comparison, MemberExpression member, Expression candidateValue, Type idType, out Expression rewritten) {
    rewritten = Expression.Empty();
    if (_isValueConverted(member) || _hasOwnIndex(member)) {
      return false;
    }

    var overload = JsonbContainment.OverloadFor(typeof(Guid))!;
    var memberArgument = Expression.Convert(Expression.Convert(member, typeof(object)), typeof(Guid));
    var value = candidateValue.Type == idType ? candidateValue : Expression.Convert(candidateValue, idType);
    var valueArgument = Expression.Convert(value, typeof(Guid));
    var containment = Expression.Call(overload, memberArgument, valueArgument);

    rewritten = _mayBeNull(candidateValue) ? _guardedAgainstNull(containment, comparison, candidateValue) : containment;
    return true;
  }

  /// <summary>
  /// Whether the value could still turn out to be null once the query runs.
  /// </summary>
  /// <remarks>
  /// A literal null has already been refused above, so a constant here is a value. Anything else is
  /// a parameter: by the time this rewrite runs Entity Framework has lifted every captured variable
  /// out of the tree, leaving a placeholder with no value attached, so whether it holds null cannot
  /// be read here at all.
  /// </remarks>
  private static bool _mayBeNull(Expression value) =>
    value is not ConstantExpression
    && (!value.Type.IsValueType || Nullable.GetUnderlyingType(value.Type) is not null);

  /// <summary>
  /// Both forms of the filter, each behind a test of whether the value is null, so that the one that
  /// answers correctly for the value the query actually runs with is the one that survives.
  /// </summary>
  /// <remarks>
  /// <para>
  /// An extraction reads a missing key as SQL NULL and so matches the row when the value is null;
  /// containment of an explicit JSON null does not match a key that is absent at all. The two
  /// disagree for exactly one value, and which value it is only becomes known when the query runs:
  /// by the time this rewrite sees the tree, Entity Framework has lifted every captured variable out
  /// of it and left a placeholder with no value attached.
  /// </para>
  /// <para>
  /// So the decision is deferred to where it can be made. A null test over a parameter is decided
  /// while the command is built for a particular set of values, and every connective here collapses
  /// around that answer: a value that is not null leaves the containment test alone, reaching the
  /// index exactly as before, and a null one leaves the comparison alone. Neither form survives into
  /// the other's SQL, so nothing is paid for the guard.
  /// </para>
  /// <para>
  /// The fallback is the original comparison rather than a reconstruction of it, which is what makes
  /// the rewrite unable to change the answer whatever that comparison was.
  /// </para>
  /// </remarks>
  /// <param name="containment">The containment test built for this equality.</param>
  /// <param name="comparison">The comparison the containment test would replace.</param>
  /// <param name="value">The value operand, whose type can hold a null.</param>
  private static BinaryExpression _guardedAgainstNull(
      Expression containment, Expression comparison, Expression value) {
    var nothing = Expression.Constant(null, value.Type);

    return Expression.OrElse(
      Expression.AndAlso(Expression.NotEqual(value, nothing), containment),
      Expression.AndAlso(Expression.Equal(value, nothing), comparison));
  }

  /// <summary>
  /// The model the member belongs to, and the document path to it from the root outwards.
  /// </summary>
  /// <remarks>
  /// Two shapes reach the same place. One keeps the row, <c>row.Data.A.B</c>, and is recognized by
  /// the chain passing through <c>Data</c> on a perspective row. The other has projected the row away
  /// first, <c>model.A.B</c>, and is recognized by the chain ending at a parameter. Either way the
  /// names come back ordered from the document root, so <c>Data.A.B</c> yields A then B.
  /// </remarks>
  private static (Type? Root, List<string> Names, string? Document, Type? Row) _resolvePath(MemberExpression member) {
    var names = new List<string>();
    Type? rootModel = null;
    string? document = null;
    Type? rowType = null;

    // Only a member _isJsonMember accepted reaches here, and its chain ends at a row's document or at a
    // range variable, so every link in it is read from an expression; none is static.
    for (Expression? current = member; current is MemberExpression link; current = link.Expression) {
      if (_isDocumentRoot(link.Member.Name) && _isPerspectiveRow(link.Expression!.Type)) {
        rootModel = link.Type;
        document = link.Member.Name;
        rowType = link.Expression.Type;
        break;
      }

      names.Insert(0, link.Member.Name);

      if (link.Expression is ParameterExpression parameter) {
        rootModel = parameter.Type;
        // A projected model has had the row removed, so the only document it can be reached through
        // is the one holding the model.
        document = nameof(PerspectiveRow<>.Data);
        break;
      }
    }

    return (rootModel, names, document, rowType);
  }

  /// <summary>
  /// Whether the member has a btree index of its own, in which case containment must stand down.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Rewriting such a filter would send the planner to the GIN index over the whole document and
  /// leave the field's own index unused. That is precisely the wasted-index situation the containment
  /// rewrite exists to correct, so producing it would be worse than leaving the filter alone.
  /// </para>
  /// <para>
  /// Only a depth-one member qualifies, because a declared index is built over
  /// <c>data -&gt;&gt; 'Key'</c> and a nested value is not reachable by that expression. A nested
  /// member therefore keeps the containment rewrite, which is correct: it has no index of its own to
  /// protect.
  /// </para>
  /// </remarks>
  private static bool _hasOwnIndex(MemberExpression member) {
    var (rootModel, names, document, _) = _resolvePath(member);

    // Only the Data document can hold a declared index. [Indexed] is written on a perspective
    // model's property, and metadata and scope are the framework's own documents with no model to
    // declare against, so there is never an index of theirs to protect.
    return rootModel is not null
        && names.Count == 1
        && string.Equals(document, nameof(PerspectiveRow<>.Data), StringComparison.Ordinal)
        && JsonIndexRegistry.HasOrdered(rootModel, names[0]);
  }

  // The lookup IModel.FindEntityType(Type) does for a type the model maps on its own, without that overload's
  // trimming annotations: the row type comes from a query expression, whose Type cannot carry them, and ILLink 11
  // follows it this far (#2233). Runs once per translated member, which EF Core's query cache then keeps.
  private static IEntityType? _findMappedEntityType(IModel model, Type clrType) {
    foreach (var entityType in model.GetEntityTypes()) {
      if (entityType.ClrType == clrType && !entityType.HasSharedClrType) {
        return entityType;
      }
    }

    return null;
  }

  /// <summary>
  /// Whether a value converter changes what this member's stored form looks like.
  /// </summary>
  /// <remarks>
  /// <para>
  /// This is the difference between losing an index and giving a wrong answer, so it is checked here
  /// rather than at translation. A converted property is written in the converter's form: an
  /// <c>int</c> configured as text lands in the document as <c>"7"</c>, not <c>7</c>. The marker's
  /// parameter is typed by the CLR type, so the containment document would be built unconverted and
  /// match nothing, while the extraction it replaced matches fine because the text rendering of a
  /// JSON string and a JSON number are the same.
  /// </para>
  /// <para>
  /// Standing down at translation time is too late: by then the marker has been chosen and its
  /// parameter typed, and the only available fallback compares a text extraction with a numeric
  /// parameter, which the database rejects outright.
  /// </para>
  /// </remarks>
  private bool _isValueConverted(MemberExpression member) {
    var (rootModel, names, document, rowType) = _resolvePath(member);

    // Both call sites ask this only after _isJsonMember has accepted the member, and _enabled has
    // already established the model. Between them that is what makes the model, the root and a
    // non-empty path certainties here rather than cases: asserted so a future caller that skips
    // either check fails loudly in development, rather than restated as a branch nothing can take.
    Debug.Assert(_model is not null);
    Debug.Assert(rootModel is not null && names.Count > 0);
    Debug.Assert(document is not null);

    // The row type as the chain gave it, falling back to constructing it from the model for a
    // projected model where the row was removed before the filter. Metadata and scope are not
    // generic in the model, so the constructed form is only correct for the Data document.
    var row = rowType is null
      ? _model.FindEntityType(typeof(PerspectiveRow<>).MakeGenericType(rootModel))
      : _findMappedEntityType(_model, rowType);
    var complex = row?.FindComplexProperty(document)?.ComplexType;
    if (complex is null) {
      // upstream-workaround: dotnet/efcore#40026. A text member of a converted scope is stored as a JSON string, its
      // natural form, so containment answers it as it did on the complex mapping (#3297).
      return !_isConvertedScopeText(row, document, names);
    }

    for (var i = 0; i < names.Count - 1; i++) {
      complex = complex.FindComplexProperty(names[i])?.ComplexType;
      if (complex is null) {
        return true;
      }
    }

    var leaf = complex.FindProperty(names[^1]);
    if (leaf is null) {
      return true;
    }

    // The converter can sit on either the property or its type mapping depending on how it was
    // configured, so check both. The rule itself lives next to the emission that has to agree with
    // it: the two answering differently is what would compile a filter into a test matching nothing.
    var converter = leaf.GetValueConverter() ?? leaf.GetTypeMapping().Converter;
    return !JsonbContainment.StoredFormIsNatural(converter, leaf.ClrType);
  }

  /// <summary>
  /// Whether the member is a text member read straight off a perspective row's scope mapped as one converted value
  /// (dotnet/efcore#40026, #3297): <c>row.Scope.TenantId</c>, <c>UserId</c>, <c>OrganizationId</c> or <c>CustomerId</c>.
  /// </summary>
  /// <remarks>upstream-workaround: dotnet/efcore#40026. Remove with the converted scope.</remarks>
  private static bool _isConvertedScopeText(IEntityType? row, string? document, List<string> names) =>
    row is not null
      && string.Equals(document, nameof(PerspectiveRow<>.Scope), StringComparison.Ordinal)
      && row.FindProperty(nameof(PerspectiveRow<>.Scope)) is not null
      && names is [nameof(PerspectiveScope.TenantId) or nameof(PerspectiveScope.UserId)
        or nameof(PerspectiveScope.OrganizationId) or nameof(PerspectiveScope.CustomerId)];

  /// <summary>
  /// Whether the expression is a member read out of a perspective's model document, rather than a
  /// real column or something else entirely.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Two shapes reach the same column. The obvious one keeps the row: <c>row.Data.Field</c>, where
  /// the chain passes through <c>Data</c> on a <see cref="PerspectiveRow{TModel}"/>.
  /// </para>
  /// <para>
  /// The other projects the row away first, as in
  /// <c>Query.Select(r =&gt; r.Data).Where(m =&gt; m.Field == value)</c>,
  /// which is how most repositories are written. The predicate then reads a member of
  /// the model directly and there is no <c>Data</c> left in the chain, but the query still runs
  /// against the same table and the member still compiles to a path into the same JSON document. It
  /// is recognized by asking the model whether a perspective row exists for that model type, which
  /// is a much tighter test than the type's shape alone.
  /// </para>
  /// </remarks>
  private bool _isJsonMember(MemberExpression member) {
    var current = member.Expression;
    while (current is not null) {
      switch (current) {
        case MemberExpression inner
          when _isDocumentRoot(inner.Member.Name) && _isPerspectiveRow(inner.Expression?.Type):
          return true;

        case MemberExpression inner:
          current = inner.Expression;
          continue;

        // The root of the chain is the range variable itself, so this is a projected model.
        case ParameterExpression parameter:
          return _isProjectedPerspectiveModel(parameter.Type);

        default:
          return false;
      }
    }

    return false;
  }

  /// <summary>
  /// Whether a perspective is stored for this model type, which is what makes a bare member of it a
  /// path into the data column rather than an ordinary property.
  /// </summary>
  private bool _isProjectedPerspectiveModel(Type type) {
    if (_model is null || !type.IsClass || type == typeof(string)) {
      return false;
    }

    return _model.FindEntityType(typeof(PerspectiveRow<>).MakeGenericType(type)) is not null;
  }

  private static bool _isPerspectiveRow(Type? type) {
    for (var current = type; current is not null; current = current.BaseType) {
      if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(PerspectiveRow<>)) {
        return true;
      }
    }

    return false;
  }

  /// <summary>Whether the subtree reads from the query's range variable, which makes it not a value.</summary>
  private static bool _referencesAQueryParameter(Expression expression) {
    var finder = new ParameterFinder();
    finder.Visit(expression);
    return finder.Found;
  }

  private static Expression _stripConverts(Expression expression) {
    var current = expression;
    while (current is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary) {
      current = unary.Operand;
    }

    return current;
  }

  private sealed class ParameterFinder : ExpressionVisitor {
    public bool Found { get; private set; }

    protected override Expression VisitParameter(ParameterExpression node) {
      Found = true;
      return base.VisitParameter(node);
    }
  }
}
