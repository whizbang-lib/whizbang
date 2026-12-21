// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data.Filters;
using HotChocolate.Internal;
using HotChocolate.Language;
using HotChocolate.Types;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// Translates a GraphQL <c>where</c> literal over a lens's row filter type into Whizbang's database-neutral predicate
/// (#3166). It walks the literal against the schema's filter input types, names each member through the generated member
/// map (<see cref="PerspectiveQueryMemberRegistry"/>), and coerces each value through its own leaf type, one at a time, so
/// no list type is created at run time and no expression is compiled.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
internal static class PerspectiveFilterTranslator {
  /// <summary>The predicate a <c>where</c> literal asks for, or null for none.</summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="rowType">The lens's row filter type.</param>
  /// <param name="literal">The literal.</param>
  /// <returns>The predicate, or null.</returns>
  /// <exception cref="GraphQLException">The filter names a member or an operation the engine cannot translate.</exception>
  public static QueryPredicate? Translate(Type model, IFilterInputType rowType, IValueNode literal) =>
    literal is ObjectValueNode node ? _object(rowType, node, Position.Root(model)) : null;

  /// <summary>
  /// Where a filter field sits: the row itself, a member path, or the element of a list or dictionary. At a dictionary's
  /// entry, before its key or value is chosen, <paramref name="EntryValue"/> describes the entry's value.
  /// </summary>
  private sealed record Position(
    Type Model, PerspectiveRowPart Part, IReadOnlyList<PerspectiveQueryMember> Path, IReadOnlyList<PerspectiveQueryMember> Members,
    string? Column = null, bool IsRoot = false, PerspectiveQueryMember? EntryValue = null,
    PerspectiveQueryMember? ElementMember = null) {
    public static Position Root(Type model) => new(model, PerspectiveRowPart.Row, [], [], IsRoot: true);

    public QueryMemberPath ToPath() => new(Part, Path, Column);

    public PerspectiveQueryMember? Leaf => Path.Count == 0 ? null : Path[^1];
  }

  private static QueryPredicate _object(IFilterInputType type, ObjectValueNode node, Position position) {
    var operands = new List<QueryPredicate>();
    foreach (var fieldNode in node.Fields) {
      var field = (IFilterField)type.Fields[fieldNode.Name.Value];
      operands.Add(field is IFilterOperationField operation
        ? _operation(type, operation, fieldNode.Value, position)
        : _member(field, fieldNode.Value, position));
    }
    return operands.Count == 1 ? operands[0] : new QueryAllOf(operands);
  }

  // A member field: the position moves to the member, and its value is filtered there.
  private static QueryPredicate _member(IFilterField field, IValueNode value, Position position) {
    if (field.Member is null && _subtypeOf(position, field) is { } subtype) {
      return _subtype(field, value, position, subtype);
    }
    var name = field.Member?.Name ?? throw _untranslatable(field, "it names no member");
    var next = _enter(position, name, field);
    return value is ObjectValueNode node
      ? _object((IFilterInputType)field.Type.NamedType(), node, next)
      : throw _untranslatable(field, "its value is not an object");
  }

  // A subtype field (as{Subtype}) of an abstract member: the member, or the list element, it is declared on.
  private static PerspectiveQueryMemberSubtype? _subtypeOf(Position position, IFilterField field) =>
    (position.Leaf ?? position.ElementMember) is { } holder ? _subtypeIn(holder.Subtypes, field.RuntimeType) : null;

  /// <summary>The subtype a field's runtime type names, or null; a field with no runtime type names none.</summary>
  /// <param name="subtypes">The subtypes of the member the field is on.</param>
  /// <param name="runtime">The field's runtime type.</param>
  /// <returns>The subtype, or null.</returns>
  /// <remarks>
  /// Internal so its contract is asserted directly: every field of the filter input types Whizbang and HotChocolate
  /// declare carries a runtime type, and a host field declared by name alone needs a handler of its own before a schema
  /// holding it can be built.
  /// </remarks>
  internal static PerspectiveQueryMemberSubtype? _subtypeIn(IReadOnlyList<PerspectiveQueryMemberSubtype> subtypes, IExtendedType? runtime) =>
    runtime is null ? null : subtypes.FirstOrDefault(s => s.Type == runtime.Source);

  // The abstract member is stored as the subtype, and the subtype's members match: the position stays on the member and
  // ranges over the subtype's members.
  private static QuerySubtype _subtype(IFilterField field, IValueNode value, Position position, PerspectiveQueryMemberSubtype subtype) {
    if (value is not ObjectValueNode node) {
      throw _untranslatable(field, "its value is not an object");
    }
    var inner = _object((IFilterInputType)field.Type.NamedType(), node, position with { Members = subtype.Members });
    return new QuerySubtype(position.ToPath(), subtype, inner);
  }

  private static Position _enter(Position position, string name, IFilterField field) {
    if (position.IsRoot) {
      return name switch {
        "Data" => new Position(position.Model, PerspectiveRowPart.Data, [],
          PerspectiveQueryMemberRegistry.MembersOf(position.Model) ?? throw _untranslatable(field, $"{Whizbang.Core.TypeNameFormatter.ForLog(position.Model)} has no registered members")),
        "Scope" => new Position(position.Model, PerspectiveRowPart.Scope, [], PerspectiveRowMembers.Scope),
        "Metadata" => new Position(position.Model, PerspectiveRowPart.Metadata, [], PerspectiveRowMembers.Metadata),
        _ => new Position(position.Model, PerspectiveRowPart.Row, [], [],
          PerspectiveRowMembers.ColumnOf(name) ?? throw _untranslatable(field, "it is not a column of the row")),
      };
    }
    if (position.EntryValue is { } entryValue) {
      return name == "Key"
        ? position with { Part = PerspectiveRowPart.ElementKey, EntryValue = null, Members = [] }
        : position with { Part = PerspectiveRowPart.Element, EntryValue = null, Members = entryValue.Members };
    }

    var member = position.Members.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.Ordinal))
      ?? throw _untranslatable(field, "it is not in the member map");
    return position with { Path = [.. position.Path, member], Members = _within(member) };
  }

  private static IReadOnlyList<PerspectiveQueryMember> _within(PerspectiveQueryMember member) =>
    member.Element is { } element ? element.Members : member.Members;

  private static QueryPredicate _operation(IFilterInputType type, IFilterOperationField field, IValueNode value, Position position) {
    var id = field.Id;
    if (id is DefaultFilterOperations.And or DefaultFilterOperations.Or) {
      var items = value is ListValueNode list ? list.Items : [value];
      var operands = items.OfType<ObjectValueNode>().Select(item => _object(type, item, position)).ToList();
      return id == DefaultFilterOperations.And ? new QueryAllOf(operands) : new QueryAnyOf(operands);
    }
    if (id is DefaultFilterOperations.Some or DefaultFilterOperations.All or DefaultFilterOperations.None) {
      return _quantified(field, value, position);
    }
    if (id == DefaultFilterOperations.Any) {
      // As a quantifier: an element that is itself a list has no member of its own to test.
      if (position.Leaf is null) {
        throw _untranslatable(field, "it is not on a list member");
      }
      return value is BooleanValueNode flag
        ? new QueryNonEmpty(position.ToPath(), flag.Value)
        : throw _untranslatable(field, "its value is neither true nor false");
    }

    var path = position.ToPath();
    var leaf = position.Leaf;
    return id switch {
      DefaultFilterOperations.Equals => new QueryComparison(path, QueryComparisonOperator.Equal, _value(field, value, leaf)),
      DefaultFilterOperations.NotEquals => new QueryComparison(path, QueryComparisonOperator.NotEqual, _value(field, value, leaf)),
      DefaultFilterOperations.In => new QueryMembership(path, _values(field, value, leaf)),
      DefaultFilterOperations.NotIn => new QueryNot(new QueryMembership(path, _values(field, value, leaf))),
      DefaultFilterOperations.GreaterThan => _compare(path, QueryComparisonOperator.GreaterThan, field, value, leaf),
      DefaultFilterOperations.GreaterThanOrEquals => _compare(path, QueryComparisonOperator.GreaterThanOrEqual, field, value, leaf),
      DefaultFilterOperations.LowerThan => _compare(path, QueryComparisonOperator.LessThan, field, value, leaf),
      DefaultFilterOperations.LowerThanOrEquals => _compare(path, QueryComparisonOperator.LessThanOrEqual, field, value, leaf),
      DefaultFilterOperations.NotGreaterThan => new QueryNot(_compare(path, QueryComparisonOperator.GreaterThan, field, value, leaf)),
      DefaultFilterOperations.NotGreaterThanOrEquals => new QueryNot(_compare(path, QueryComparisonOperator.GreaterThanOrEqual, field, value, leaf)),
      DefaultFilterOperations.NotLowerThan => new QueryNot(_compare(path, QueryComparisonOperator.LessThan, field, value, leaf)),
      DefaultFilterOperations.NotLowerThanOrEquals => new QueryNot(_compare(path, QueryComparisonOperator.LessThanOrEqual, field, value, leaf)),
      DefaultFilterOperations.Contains => _text(path, QueryTextMatchKind.Contains, field, value),
      DefaultFilterOperations.NotContains => new QueryNot(_text(path, QueryTextMatchKind.Contains, field, value)),
      DefaultFilterOperations.StartsWith => _text(path, QueryTextMatchKind.StartsWith, field, value),
      DefaultFilterOperations.NotStartsWith => new QueryNot(_text(path, QueryTextMatchKind.StartsWith, field, value)),
      DefaultFilterOperations.EndsWith => _text(path, QueryTextMatchKind.EndsWith, field, value),
      DefaultFilterOperations.NotEndsWith => new QueryNot(_text(path, QueryTextMatchKind.EndsWith, field, value)),
      _ => throw _untranslatable(field, $"operation {id} has no translation"),
    };
  }

  // An ordering against null is refused, as HotChocolate's own handlers refuse it, rather than answered as no rows.
  private static QueryComparison _compare(
      QueryMemberPath path, QueryComparisonOperator op, IFilterOperationField field, IValueNode value, PerspectiveQueryMember? leaf) =>
    value is NullValueNode
      ? throw _untranslatable(field, "an ordering takes a value, not null")
      : new(path, op, _value(field, value, leaf));

  private static QueryTextMatch _text(QueryMemberPath path, QueryTextMatchKind kind, IFilterOperationField field, IValueNode value) =>
    value is StringValueNode text
      ? new QueryTextMatch(path, kind, text.Value)
      : throw _untranslatable(field, "its value is not text");

  private static QueryQuantified _quantified(IFilterOperationField field, IValueNode value, Position position) {
    var list = position.Leaf ?? throw _untranslatable(field, "it is not on a list member");
    var quantifier = field.Id switch {
      DefaultFilterOperations.Some => QueryQuantifier.Some,
      DefaultFilterOperations.All => QueryQuantifier.All,
      _ => QueryQuantifier.None,
    };
    var element = list.Element ?? throw _untranslatable(field, "the member map holds no element for it");
    var entry = list.Shape == PerspectiveQueryMemberShape.Dictionary;
    var inner = new Position(position.Model, PerspectiveRowPart.Element, [], entry ? [] : element.Members,
      EntryValue: entry ? element : null, ElementMember: entry ? null : element);
    var elementType = (IFilterInputType)field.Type.NamedType();
    if (value is not ObjectValueNode node) {
      throw _untranslatable(field, "its value is not an object");
    }
    // A scalar element is filtered at a path holding the element itself, so an enumeration stored by name binds its name.
    var at = element.Shape == PerspectiveQueryMemberShape.Scalar && !entry ? inner with { Path = [element] } : inner;
    var predicate = _object(elementType, node, at);
    return new QueryQuantified(position.ToPath(), quantifier, _elementRooted(predicate));
  }

  // A scalar element is filtered at a path holding the element itself, so it is read with its type; the dialect reads
  // the element, not a member of it.
  private static QueryPredicate _elementRooted(QueryPredicate predicate) => predicate switch {
    QueryAllOf all => new QueryAllOf(_eachElementRooted(all.Operands)),
    QueryAnyOf any => new QueryAnyOf(_eachElementRooted(any.Operands)),
    QueryNot not => new QueryNot(_elementRooted(not.Operand)),
    QueryComparison c when _isElementItself(c.Member) => c with { Member = c.Member with { Members = [] } },
    QueryMembership m when _isElementItself(m.Member) => m with { Member = m.Member with { Members = [] } },
    QueryTextMatch t when _isElementItself(t.Member) => t with { Member = t.Member with { Members = [] } },
    _ => predicate,
  };

  private static List<QueryPredicate> _eachElementRooted(IReadOnlyList<QueryPredicate> operands) => [.. operands.Select(_elementRooted)];

  private static bool _isElementItself(QueryMemberPath path) =>
    path.Part == PerspectiveRowPart.Element && path.Members.Count == 1 && path.Members[0].Name.Length == 0;

  /// <summary>One value, coerced through the operation's leaf type; an enumeration stored by name is bound as its name.</summary>
  /// <param name="field">The operation.</param>
  /// <param name="value">The value's literal.</param>
  /// <param name="leaf">The member compared, when the operation is on one.</param>
  /// <returns>The value as the member reads it.</returns>
  /// <remarks>
  /// Internal so two of its contracts are asserted directly: a text match never coerces through here (it reads the
  /// literal's text), so a char member taking a whole text in a text match is unreachable from a request; and only
  /// operations whose type is a leaf reach a value.
  /// </remarks>
  internal static object? _value(IFilterOperationField field, IValueNode value, PerspectiveQueryMember? leaf) {
    if (value is NullValueNode) {
      return null;
    }
    var coerced = _leafOf(field).CoerceInputLiteral(value);
    if (leaf is not null && (Nullable.GetUnderlyingType(leaf.Type) ?? leaf.Type) == typeof(char) && coerced is string text && !_isTextMatch(field)) {
      // A char member is a one-character String in the schema (#3166): compared, it takes exactly one character.
      return text.Length == 1 ? text[0] : throw new GraphQLException(ErrorBuilder.New()
        .SetMessage($"The filter field '{field.Name}' compares a char member, which takes a one-character string; '{text}' has {text.Length}.")
        .SetCode("WHIZBANG_SQL_CHAR_LENGTH")
        .Build());
    }
    return leaf?.EnumAsName == true && coerced is Enum named ? named.ToString() : coerced;
  }

  private static bool _isTextMatch(IFilterOperationField field) => field.Id is DefaultFilterOperations.Contains
    or DefaultFilterOperations.NotContains or DefaultFilterOperations.StartsWith or DefaultFilterOperations.NotStartsWith
    or DefaultFilterOperations.EndsWith or DefaultFilterOperations.NotEndsWith;

  // Each item of a list value coerced on its own, so no list of the value's type is built.
  private static List<object?> _values(IFilterOperationField field, IValueNode value, PerspectiveQueryMember? leaf) {
    var items = value is ListValueNode list ? list.Items : [value];
    return [.. items.Select(item => _value(field, item, leaf))];
  }

  private static ILeafType _leafOf(IFilterOperationField field) =>
    field.Type.NamedType() as ILeafType ?? throw _untranslatable(field, "its value type is not a scalar or an enumeration");

  private static GraphQLException _untranslatable(IFilterField field, string why) =>
    new(ErrorBuilder.New()
      .SetMessage($"The filter field '{field.Name}' cannot be translated by Whizbang's SQL engine: {why}.")
      .SetCode("WHIZBANG_SQL_UNTRANSLATABLE")
      .Build());
}
