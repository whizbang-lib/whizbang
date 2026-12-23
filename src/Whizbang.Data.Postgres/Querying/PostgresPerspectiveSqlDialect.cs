// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Data.Postgres.Perspectives;
using static Whizbang.Data.Postgres.Querying.PerspectiveMemberSql;

namespace Whizbang.Data.Postgres.Querying;

/// <summary>
/// The PostgreSQL dialect of Whizbang's SQL engine (#3166): reads a member out of a perspective's <c>jsonb</c> documents
/// or its promoted column exactly as the index over it is built, binds every value in the form the document stores it,
/// and answers a missing value as C# does, through the member SQL the collective apply shares
/// (<see cref="PerspectiveMemberSql"/>).
/// </summary>
/// <remarks>
/// The scope predicate, the live-record predicate and the expiry rule come first in every statement and the request's
/// filter is ANDed after them, so no request can widen past them. Rows are ordered by the request's terms and then by
/// the row id, so a page never overlaps or skips rows that tie.
/// </remarks>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Querying/PostgresPerspectiveSqlDialectTests.cs</tests>
public sealed class PostgresPerspectiveSqlDialect : IPerspectiveSqlDialect {
  private const string PREFIX = "q";
  private const string TABLE_ALIAS = "r";
  private const string ROW = TABLE_ALIAS + ".";

  /// <summary>The one instance; the dialect holds no state.</summary>
  public static PostgresPerspectiveSqlDialect Instance { get; } = new();

  /// <inheritdoc/>
  public string Name => "PostgreSQL";

  /// <inheritdoc/>
  public string QuoteIdentifier(string identifier) => PgIdentifier.QuoteFolded(identifier);

  /// <inheritdoc/>
  public PerspectiveSqlStatement ReadRows(PerspectiveSqlRequest request) {
    ArgumentNullException.ThrowIfNull(request);
    var renderer = new Renderer(request.Model);
    var sql = new StringBuilder("SELECT ").AppendJoin(", ", _columns(request))
      .Append(" FROM ").Append(request.Table).Append(" " + TABLE_ALIAS);
    renderer.AppendWhere(sql, request);
    sql.Append(" ORDER BY ");
    foreach (var term in request.Query.Order) {
      sql.Append(renderer.Order(term)).Append(", ");
    }
    sql.Append(ROW).Append("id");
    if (request.Query.Take is { } take) {
      sql.Append(" LIMIT @").Append(renderer.Param("take", take));
    }
    if (request.Query.Skip is { } skip and > 0) {
      sql.Append(" OFFSET @").Append(renderer.Param("skip", skip));
    }
    return renderer.Statement(sql);
  }

  /// <inheritdoc/>
  public PerspectiveSqlStatement CountRows(PerspectiveSqlRequest request) {
    ArgumentNullException.ThrowIfNull(request);
    var renderer = new Renderer(request.Model);
    var sql = new StringBuilder("SELECT count(*) FROM ").Append(request.Table).Append(" " + TABLE_ALIAS);
    renderer.AppendWhere(sql, request);
    return renderer.Statement(sql);
  }

  /// <summary>The columns a read selects, in the order <see cref="PostgresPerspectiveQueryReader"/> reads them.</summary>
  /// <param name="request">The request.</param>
  /// <returns>The column expressions.</returns>
  internal static IReadOnlyList<string> _columns(PerspectiveSqlRequest request) {
    var select = request.Query.Select;
    List<string> columns = [
      ROW + "id", ROW + "created_at", ROW + "updated_at", ROW + "version",
      (select & PerspectiveRowParts.Data) != 0 ? ROW + "data::text" : "NULL::text",
      (select & PerspectiveRowParts.Scope) != 0 ? ROW + "scope::text" : "NULL::text",
      (select & PerspectiveRowParts.Metadata) != 0 ? ROW + "metadata::text" : "NULL::text",
    ];
    if ((select & PerspectiveRowParts.Data) != 0) {
      foreach (var column in request.SplitColumns) {
        columns.Add(column.IsVector
          ? SharedVectorColumns.SelectVector(column, request.Database, request.Table)
          : ROW + PgIdentifier.QuoteFolded(column.Name));
      }
    }
    return columns;
  }

  /// <summary>Whether a member's type is a <see cref="Guid"/> or a nullable one.</summary>
  /// <param name="type">The member's type, when the read carries one.</param>
  /// <returns>True for a Guid.</returns>
  /// <remarks>
  /// Internal so its contract is asserted directly: every read but the row id carries its member's type, and the row id
  /// is told apart by its kind before this is asked, so a read without a type never reaches it.
  /// </remarks>
  internal static bool _isGuid(Type? type) => type is not null && (Nullable.GetUnderlyingType(type) ?? type) == typeof(Guid);

  /// <summary>Renders one statement's conditions and orderings, collecting its parameters.</summary>
  private sealed class Renderer(Type model) {
    private readonly Dictionary<string, object?> _parameters = new(StringComparer.Ordinal);
    private int _aliases;

    public string Param(string name, object? value) {
      var unique = UniqueName(_parameters, PREFIX + "_" + name);
      _parameters[unique] = value;
      return unique;
    }

    public PerspectiveSqlStatement Statement(StringBuilder sql) => new(sql.ToString(), [.. _parameters]);

    // WHERE <scope> AND <live> AND <expiry> AND (<filter>): the source's conditions first, the request's last.
    public void AppendWhere(StringBuilder sql, PerspectiveSqlRequest request) {
      var conditions = new List<string>();
      if (request.Scope is { } scope) {
        conditions.Add(Predicate(scope, negated: false, element: null));
      }
      if (request.TableHasLives) {
        conditions.Add(request.RecordSet switch {
          PerspectiveRecordSet.Live => ROW + "deleted_id = " + PerspectiveLifeKeys.LiveKeyLiteral,
          PerspectiveRecordSet.Deleted => ROW + "deleted_id <> " + PerspectiveLifeKeys.LiveKeyLiteral,
          _ => "TRUE",
        });
      } else if (request.RecordSet == PerspectiveRecordSet.Deleted) {
        conditions.Add("FALSE");
      }
      if (request.ExpiresAfterSeconds is { } seconds) {
        // As the EF Core lens: an explicit expiry replaces the sliding rule; a row without one expires by business time.
        var now = Param("now", request.Now);
        var cutoff = Param("cutoff", request.Now.AddSeconds(-seconds));
        conditions.Add($"(CASE WHEN {ROW}expires_at IS NOT NULL THEN {ROW}expires_at > @{now} ELSE {ROW}updated_at > @{cutoff} END)");
      }
      if (request.Query.Filter is { } filter) {
        conditions.Add("(" + Predicate(filter, negated: false, element: null) + ")");
      }
      if (conditions.Count > 0) {
        sql.Append(" WHERE ").AppendJoin(" AND ", conditions);
      }
    }

    // A predicate; negated says it sits under a NOT, where a missing value must answer false before the negation.
    public string Predicate(QueryPredicate predicate, bool negated, Element? element) => predicate switch {
      QueryAllOf all => all.Operands.Count == 0 ? "TRUE" : "(" + string.Join(" AND ", all.Operands.Select(o => Predicate(o, negated, element))) + ")",
      QueryAnyOf any => any.Operands.Count == 0 ? "FALSE" : "(" + string.Join(" OR ", any.Operands.Select(o => Predicate(o, negated, element))) + ")",
      QueryNot not => "NOT (" + Predicate(not.Operand, negated: true, element) + ")",
      QueryNever => "FALSE",
      QueryComparison comparison => _comparison(comparison, negated, element),
      QueryMembership membership => Membership(Read(membership.Member, element), membership.Values, negated, PREFIX, _parameters),
      QueryOverlap overlap => $"{_document(overlap.Member, element)} ?| @{Param("principals", overlap.Values.ToArray())}::text[]",
      QueryTextMatch text => _text(text, negated, element),
      QueryQuantified quantified => _quantified(quantified, element),
      QueryNonEmpty nonEmpty => _nonEmpty(nonEmpty, element),
      QuerySubtype subtype => _subtype(subtype, negated, element),
      QueryProtectedLookup lookup => _lookup(lookup, negated, element),
      _ => throw new NotSupportedException($"The PostgreSQL dialect has no translation for {TypeNameFormatter.ForLog(predicate.GetType())}."),
    };

    private string _comparison(QueryComparison comparison, bool negated, Element? element) {
      var read = Read(comparison.Member, element);
      var op = comparison.Operator switch {
        QueryComparisonOperator.Equal => "=",
        QueryComparisonOperator.NotEqual => "<>",
        QueryComparisonOperator.LessThan => "<",
        QueryComparisonOperator.LessThanOrEqual => "<=",
        QueryComparisonOperator.GreaterThan => ">",
        _ => ">=",
      };
      if (op is "=" or "<>") {
        return CompareWithValue(read, op, comparison.Value, negated, PREFIX, _parameters);
      }

      // An ordering comparison. A uuid (a Guid member or the row id) compares as a uuid, as Entity Framework compares it;
      // every other ordered member compares on its scale.
      string compared;
      if (read.Kind is MemberReadKind.Uuid or MemberReadKind.StrongId || _isGuid(read.MemberType)) {
        compared = read.Sql + " " + op + " @" + Param(read.PropName.ToLowerInvariant(), Bind(comparison.Value, read));
      } else {
        compared = OrderAgainstValue(Ordered(read, TypeNameFormatter.ForLog(model)), op, comparison.Value, columnOnLeft: true, negated, PREFIX, _parameters);
      }
      return negated ? _orFalse(compared) : compared;
    }

    private string _text(QueryTextMatch text, bool negated, Element? element) {
      var read = Read(text.Member, element);
      var escaped = text.Value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
      var matched = text.Kind switch {
        QueryTextMatchKind.Contains => $"strpos({read.Sql}, @{Param("text", text.Value)}) > 0",
        QueryTextMatchKind.StartsWith => $"{read.Sql} LIKE @{Param("text", escaped + "%")} ESCAPE '\\'",
        _ => $"{read.Sql} LIKE @{Param("text", "%" + escaped)} ESCAPE '\\'",
      };
      return negated ? _orFalse(matched) : matched;
    }

    // EXISTS over the list's elements (or the dictionary's entries). All is "no element fails", made false for a
    // missing value first, so a missing member of an element fails it as C# would.
    private string _quantified(QueryQuantified quantified, Element? element) {
      var alias = "e" + (++_aliases).ToString(CultureInfo.InvariantCulture);
      var member = quantified.Member.Leaf
        ?? throw new NotSupportedException("A quantifier needs the list member it ranges over.");
      var dictionary = member.Shape == PerspectiveQueryMemberShape.Dictionary;
      var source = _document(quantified.Member, element);
      var inner = new Element(alias, dictionary, member.Element);
      // A dictionary is stored as an array of {"Key": .., "Value": ..} pairs (#1911), so both range over array elements.
      var from = $"jsonb_array_elements(CASE WHEN jsonb_typeof({source}) = 'array' THEN {source} ELSE '[]'::jsonb END) AS {alias}(value)";
      return quantified.Quantifier switch {
        QueryQuantifier.Some => $"EXISTS (SELECT 1 FROM {from} WHERE {Predicate(quantified.Element, negated: false, inner)})",
        QueryQuantifier.None => $"NOT EXISTS (SELECT 1 FROM {from} WHERE {Predicate(quantified.Element, negated: false, inner)})",
        _ => $"NOT EXISTS (SELECT 1 FROM {from} WHERE NOT COALESCE({Predicate(quantified.Element, negated: true, inner)}, FALSE))",
      };
    }

    private string _nonEmpty(QueryNonEmpty nonEmpty, Element? element) {
      var source = _document(nonEmpty.Member, element);
      var length = $"(CASE WHEN jsonb_typeof({source}) = 'array' THEN jsonb_array_length({source}) ELSE 0 END)";
      return length + (nonEmpty.HasElements ? " > 0" : " = 0");
    }

    private string _subtype(QuerySubtype subtype, bool negated, Element? element) {
      // On a member, its own discriminator; on a list element (the path holds no member), the element's.
      var owner = subtype.Member.Leaf ?? element?.Member
        ?? throw new NotSupportedException("A subtype test needs the member or the list element it is declared on.");
      var discriminator = owner.Discriminator!;
      var holder = subtype.Member.Members.Count == 0 ? _elementValue(element!) : _document(subtype.Member, element);
      var stored = holder + " ->> " + _literal(discriminator);
      var isSubtype = $"{stored} = @{Param("subtype", subtype.Subtype.Discriminator)}";
      if (subtype.Inner is null) {
        return negated ? _orFalse(isSubtype) : isSubtype;
      }
      var inner = Predicate(subtype.Inner, negated, element);
      return negated ? $"(COALESCE({isSubtype}, FALSE) AND {inner})" : $"({isSubtype} AND {inner})";
    }

    public string Order(QueryOrder order) {
      var direction = order.Descending ? " DESC" : " ASC";
      return order switch {
        QueryVectorDistanceOrder distance => _distance(distance) + direction,
        QueryMemberOrder { Subtype: { } subtype } member => _subtypeOrder(member, subtype) + direction,
        QueryMemberOrder member => Read(member.Member, element: null).Sql + direction,
        _ => throw new NotSupportedException($"The PostgreSQL dialect has no ordering for {TypeNameFormatter.ForLog(order.GetType())}."),
      };
    }

    private string _distance(QueryVectorDistanceOrder distance) {
      var vector = Read(distance.Member, element: null).Sql;
      var to = "[" + string.Join(",", distance.To.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + "]";
      var op = distance.Metric switch {
        VectorDistanceMetric.L2 => "<->",
        VectorDistanceMetric.InnerProduct => "<#>",
        _ => "<=>",
      };
      return $"(({vector})::vector {op} @{Param("vector", to)}::vector)";
    }

    // A member of one subtype of an abstract member: the rows stored as that subtype order by it, the rest sort as missing.
    private string _subtypeOrder(QueryMemberOrder member, PerspectiveQueryMemberSubtype subtype) {
      if (member.Member.Members.Count < 2) {
        throw new NotSupportedException("A subtype ordering needs the abstract member it ranges over.");
      }
      var owner = member.Member with { Members = [.. member.Member.Members.Take(member.Member.Members.Count - 1)] };
      var discriminator = _document(owner, element: null) + " ->> " + _literal(_abstractOwner(member.Member).Discriminator!);
      return $"(CASE WHEN {discriminator} = @{Param("subtype", subtype.Discriminator)} THEN {Read(member.Member, element: null).Sql} END)";
    }

    private static PerspectiveQueryMember _abstractOwner(QueryMemberPath path) => path.Members[^2];

    // The member as SQL reads it, through its promoted column when it has one.
    public MemberRead Read(QueryMemberPath path, Element? element) {
      switch (path.Part) {
        case PerspectiveRowPart.Row:
          return path.Column == "id" ? RowIdRead(ROW) : RowColumnRead(ROW + path.Column, path.Column!, _rowColumnType(path.Column!));
        case PerspectiveRowPart.ElementKey:
          return ValueRead(element!.Alias + ".value ->> 'Key'", "key", typeof(string));
        case PerspectiveRowPart.Element when path.Members.Count == 0:
          return ValueRead(_elementValue(element!) + " #>> '{}'", "element", element!.Member?.Type ?? typeof(string));
      }

      var leaf = path.Leaf!;
      if (path.Part == PerspectiveRowPart.Data && path.Members.Count == 1
          && CollectivePhysicalColumns.Resolve(model, leaf.Name) is { } field) {
        return PhysicalRead(ROW, field, leaf.Name, leaf.Type);
      }

      var container = _container(path, element, path.Members.Count - 1);
      var read = DocumentRead("", container, leaf.JsonKey, leaf.Name, leaf.Type, numeric: false, out _);
      var owner = _owner(path);
      return owner is not null && PerspectiveMemberDefaultRegistry.TryResolve(owner, leaf.Name, out var declared)
        ? read with { AbsentAs = declared }
        : read;
    }

    // The type a path's last member is declared on, whose declared defaults it reads an absent key as.
    private Type? _owner(QueryMemberPath path) {
      if (path.Members.Count > 1) {
        return path.Members[^2].Type;
      }
      return path.Part == PerspectiveRowPart.Data ? model : null;
    }

    // The jsonb value a path's first <paramref name="depth"/> members lead to, as an expression.
    private static string _container(QueryMemberPath path, Element? element, int depth) {
      var root = path.Part switch {
        PerspectiveRowPart.Scope => ROW + "scope",
        PerspectiveRowPart.Metadata => ROW + "metadata",
        PerspectiveRowPart.Element => _elementValue(element!),
        _ => ROW + "data",
      };
      var text = new StringBuilder(root);
      for (var i = 0; i < depth; i++) {
        text.Append(" -> ").Append(_literal(path.Members[i].JsonKey));
      }
      return text.Length == root.Length ? root : text.Insert(0, '(').Append(')').ToString();
    }

    // The jsonb value of a whole member (a list, a dictionary, an object), through its promoted jsonb column when it has one.
    private string _document(QueryMemberPath path, Element? element) {
      var leaf = path.Leaf!;
      if (path.Part == PerspectiveRowPart.Data && path.Members.Count == 1
          && CollectivePhysicalColumns.Resolve(model, leaf.Name) is { IsJsonbColumn: true } field) {
        return ROW + PgIdentifier.QuoteFolded(field.ColumnName);
      }
      return "(" + _container(path, element, path.Members.Count - 1) + " -> " + _literal(leaf.JsonKey) + ")";
    }

    // An element itself, or for a dictionary entry its value.
    private static string _elementValue(Element element) =>
      element.IsEntry ? "(" + element.Alias + ".value -> 'Value')" : element.Alias + ".value";

    // The stored lookup hash of an indexed protected member against the values' hashes (#2918).
    private string _lookup(QueryProtectedLookup lookup, bool negated, Element? element) {
      var stored = $"jsonb_extract_path_text({_container(lookup.Member, element, lookup.Member.Members.Count - 1)}, {_literal(lookup.Member.Leaf!.JsonKey)}, 'h')";
      var hashes = lookup.Hashes.Where(h => h is not null).Select(h => "@" + Param("hash", h)).ToList();
      var nullListed = lookup.Hashes.Any(h => h is null);
      string matched;
      if (hashes.Count == 0) {
        matched = stored + " IS NULL";
      } else {
        matched = (hashes.Count == 1 ? stored + " = " + hashes[0] : stored + " IN (" + string.Join(", ", hashes) + ")")
          + (nullListed ? " OR " + stored + " IS NULL" : "");
        matched = nullListed ? "(" + matched + ")" : matched;
      }
      if (lookup.NotEqual) {
        return hashes.Count == 0 ? stored + " IS NOT NULL" : "(" + stored + " <> " + hashes[0] + " OR " + stored + " IS NULL)";
      }
      return negated ? _orFalse(matched) : matched;
    }

    private static Type _rowColumnType(string column) => column == "version" ? typeof(int) : typeof(DateTime);

    // A JSON key as a SQL literal; keys come from generated metadata, never from a request, and are escaped all the same.
    private static string _literal(string key) => "'" + key.Replace("'", "''", StringComparison.Ordinal) + "'";

    // A negated predicate counts a missing value as not matching: NULL becomes FALSE, so NOT over it is TRUE.
    private static string _orFalse(string predicate) => "COALESCE(" + predicate + ", FALSE)";
  }

  /// <summary>The element a quantifier ranges over: its alias, whether it is a dictionary entry, and its description.</summary>
  private sealed record Element(string Alias, bool IsEntry, PerspectiveQueryMember? Member);

}
