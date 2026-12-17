// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Postgres.Querying;

/// <summary>What a member read is, because it decides how a value bound against it is typed.</summary>
internal enum MemberReadKind {
  /// <summary>A jsonb <c>-&gt;&gt;</c> extraction. Text, so the value is compared as text.</summary>
  JsonText,

  /// <summary>
  /// A jsonb <c>-&gt;&gt;</c> extraction cast to its member's store type, the expression an <c>[Indexed]</c> member's
  /// index is built over, so the value binds as the scalar the document stores (#2823).
  /// </summary>
  JsonTyped,

  /// <summary>The row's <c>id</c>, a real uuid column.</summary>
  Uuid,

  /// <summary>A <c>[PhysicalField]</c> column, so the value binds as the scalar the column stores.</summary>
  Physical,

  /// <summary>
  /// A strong id (<see cref="IWhizbangId"/>) in a jsonb document, read in either stored form as a uuid, so the
  /// value binds as its <see cref="Guid"/>.
  /// </summary>
  StrongId,

  /// <summary>
  /// A column of the row itself (its timestamps, its version), compared as the column's own type: a temporal as a
  /// timestamp, never as a stored microsecond count. The collective apply never reads one.
  /// </summary>
  RowColumn,
}

/// <summary>
/// A member of a perspective row as SQL reads it: the SQL that reads it, the property name a bound parameter is named
/// after, what the read is, for a physical column its declaration, the member's type, and the value an absent document
/// key reads as (its declared default), if any. They travel together because a value is bound against all of them at
/// once, and a comparison that split them would bind text at a uuid.
/// </summary>
internal readonly record struct MemberRead(
  string Sql, string PropName, MemberReadKind Kind, PerspectivePhysicalField? Physical = null, Type? MemberType = null,
  object? AbsentAs = null);

/// <summary>
/// What a compared number means, because two operands can be compared only on the same scale: a jsonb temporal
/// is a microsecond count and a physical temporal column is a timestamp, a date, a time or an interval.
/// </summary>
internal enum OrderingScale {
  /// <summary>A plain number, in a document or in a column.</summary>
  Number,

  /// <summary>A temporal stored in a document, as its microsecond count.</summary>
  StoredMicroseconds,

  /// <summary>A temporal in a physical column of its own type.</summary>
  ColumnTemporal,
}

/// <summary>
/// An ordering operand that is a member: its SQL, what it is, which decides how a value binds, and the value it reads
/// an absent document key or a NULL column as, if any: its declared default or a <c>??</c> fallback.
/// </summary>
internal readonly record struct OrderedRead(string Sql, MemberRead Read, OrderingScale Scale, object? AbsentAs);

/// <summary>
/// A perspective member in SQL: how a member of a row is read (a jsonb key, through its store type or as text; a strong
/// id in either stored form; a promoted column; the row id), how a value is bound against it, and how it is compared
/// with a value, with another member, ordered and tested for membership, with C#'s answer for a missing value and for a
/// member that reads an absent key as its declared default.
/// </summary>
/// <remarks>
/// <para>
/// One translation for every SQL front end over perspective rows (#3166): the collective apply's predicate compiler walks
/// a LINQ expression and the GraphQL SQL provider walks a filter syntax tree, and both write their member comparisons
/// here, so a member compares the same way in both and every read stays the expression its index is built over.
/// </para>
/// <para>
/// Nothing here walks an expression or reads a type's attributes: a front end resolves a member to a
/// <see cref="MemberRead"/> and a value to an object, and hands both in.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/CollectivePredicateSqlGoldenTests.cs</tests>
internal static class PerspectiveMemberSql {
  // The store type a char is read as: the cast Entity Framework compares a char through (#2986).
  internal const string CHAR_STORE_TYPE = "character(1)";

  internal const string COALESCE_OPEN = "COALESCE(";

  // Whether a column can read as SQL NULL where the replay holds null: a member with no declared default (a document
  // key that is absent or JSON null, a physical column), but never the row id, and never a member that reads an absent
  // key as its declared default.
  internal static bool CanReadNull(in MemberRead column) => column.AbsentAs is null && column.Kind != MemberReadKind.Uuid;

  /// <summary>
  /// An equality or inequality between two columns, null-safe where C# and SQL part ways about a null (#3000): C# holds
  /// <c>null == null</c> true and <c>null != v</c> true, SQL holds both unknown. Two columns that cannot read as NULL
  /// compare as they always have (<see cref="Correlate"/>), as does a positive equality outside a NOT with only one
  /// side that can: a null there is false in both languages. Both sides able to read as NULL add
  /// <c>(a IS NULL AND b IS NULL)</c> to a positive equality, which keeps <c>a = b</c> for an index; an inequality, and
  /// an equality under a NOT, become <c>IS DISTINCT FROM</c> and <c>IS NOT DISTINCT FROM</c>, which are two-valued.
  /// </summary>
  internal static string CompareMembers(
      in MemberRead left, string op, in MemberRead right, bool negated, string prefix,
      Dictionary<string, object?> parameters) {
    var leftElse = BindAbsentAs(left, prefix, parameters);
    var rightElse = BindAbsentAs(right, prefix, parameters);
    var leftNull = CanReadNull(left);
    var rightNull = CanReadNull(right);
    if ((!leftNull && !rightNull) || (op == "=" && !negated && !(leftNull && rightNull))) {
      return Correlate(left.Sql, leftElse, op, right.Sql, rightElse, negated);
    }
    if (op == "=" && !negated) {
      return "(" + left.Sql + " = " + right.Sql + " OR (" + left.Sql + " IS NULL AND " + right.Sql + " IS NULL))";
    }
    var distinct = op == "=" ? " IS NOT DISTINCT FROM " : " IS DISTINCT FROM ";
    return Coalesce(left.Sql, leftElse) + distinct + Coalesce(right.Sql, rightElse);
  }

  // (<comparison> OR <read> IS NULL): the comparison, and the rows whose key is absent.
  internal static string OrAbsent(string comparison, string read) => "(" + comparison + " OR " + read + " IS NULL)";

  /// <summary>
  /// A comparison of two columns, either of which may read an absent key as a known value (its placeholder given, or
  /// null when it reads one as null). Outside a negation the left side is expanded so its own read stays bare:
  /// <c>(L op R OR (L IS NULL AND @default op R))</c>, the right side coalesced when it too has a default; with only
  /// the right side defaulted it is the one expanded. Under a negation, where no index answers anyway, both sides are
  /// coalesced, which is never null for a defaulted side.
  /// </summary>
  internal static string Correlate(string left, string? leftElse, string op, string right, string? rightElse, bool negated) {
    var coalescedRight = Coalesce(right, rightElse);
    if (negated) {
      return Coalesce(left, leftElse) + " " + op + " " + coalescedRight;
    }
    if (leftElse is not null) {
      return "(" + left + " " + op + " " + coalescedRight + " OR (" + left + " IS NULL AND " + leftElse + " " + op + " "
        + coalescedRight + "))";
    }
    if (rightElse is not null) {
      return "(" + left + " " + op + " " + right + " OR (" + right + " IS NULL AND " + left + " " + op + " " + rightElse
        + "))";
    }
    return left + " " + op + " " + right;
  }

  // COALESCE(<read>, <placeholder>), or the read alone when there is no placeholder.
  internal static string Coalesce(string read, string? placeholder) =>
    placeholder is null ? read : COALESCE_OPEN + read + ", " + placeholder + ")";

  // Binds the value a column reads an absent key as, for a comparison that needs it in the SQL, and returns its
  // placeholder; null when the column reads an absent key as null.
  internal static string? BindAbsentAs(in MemberRead column, string prefix, Dictionary<string, object?> parameters) {
    if (column.AbsentAs is not { } absent) {
      return null;
    }
    var paramName = UniqueName(parameters, $"{prefix}_{column.PropName.ToLowerInvariant()}_else");
    parameters[paramName] = Bind(absent, column);
    return Placeholder(column, paramName);
  }

  // A bound value's placeholder, cast to the column's type where the bound text would otherwise turn the comparison into
  // one of text: a char read as character(1) compared with a text parameter is compared as text, and its index, built
  // over the character(1) cast, goes unused (#2986). Every other bound value already arrives as the column's type.
  internal static string Placeholder(in MemberRead column, string paramName) =>
    column is { Kind: MemberReadKind.JsonTyped, MemberType: var member } && IsChar(member!)
      ? "@" + paramName + "::" + CHAR_STORE_TYPE
      : "@" + paramName;

  internal static bool IsChar(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(char);

  /// <summary>
  /// How a known value compares with a bound one, as PostgreSQL compares them: numbers on the wider of their two types
  /// (a <c>real</c> against a <c>double precision</c> as a double, an integer against a <c>numeric</c> as a decimal),
  /// anything else by equality alone. Null when the bound value is null, which no comparison holds for.
  /// </summary>
  internal static int? CompareKnown(object known, object? bound) => (known, bound) switch {
    (_, null) => null,
    (double or float, _) or (_, double or float) =>
      Convert.ToDouble(known, CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(bound, CultureInfo.InvariantCulture)),
    (decimal, _) or (_, decimal) =>
      Convert.ToDecimal(known, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(bound, CultureInfo.InvariantCulture)),
    (long k, long b) => k.CompareTo(b),
    _ => known.Equals(bound) ? 0 : 1,
  };

  // Whether a comparison holds, given how its left operand compares with its right.
  internal static bool Holds(string op, int? comparison) => comparison is { } c && op switch {
    "=" => c == 0,
    "<>" => c != 0,
    "<" => c < 0,
    "<=" => c <= 0,
    ">" => c > 0,
    _ => c >= 0,
  };

  // The ordered counterpart of BindAbsentAs: the known value bound on the column's terms, or null when there is none.
  internal static string? BindOrderedAbsentAs(in OrderedRead column, string prefix, Dictionary<string, object?> parameters) =>
    column.AbsentAs is { } absent ? BindOrderedConstant(column, absent, "_else", prefix, parameters) : null;

  internal static void EnsureSameScale(in OrderedRead left, in OrderedRead right) {
    if (left.Scale != right.Scale) {
      throw new NotSupportedException(
        $"A collective ordering comparison between {left.Read.PropName} and {right.Read.PropName} compares a " +
        "temporal stored in the document (a microsecond count) with one in a physical column (a timestamp). Compare " +
        "each against a value instead.");
    }
  }

  // Binds a value an ordered column is compared with, or reads a NULL as, on the column's terms, and returns its
  // placeholder.
  internal static string BindOrderedConstant(
      in OrderedRead column, object? value, string suffix, string prefix, Dictionary<string, object?> parameters) {
    var name = UniqueName(parameters, $"{prefix}_{column.Read.PropName.ToLowerInvariant()}{suffix}");
    parameters[name] = column.Read switch {
      { Physical: { } field } => ToColumnInstant(CollectivePhysicalColumns.ColumnValue(field, value)),
      { Kind: MemberReadKind.RowColumn } => ToColumnInstant(value),
      _ => ToStoredNumber(value),
    };
    return "@" + name;
  }

  // Npgsql writes a DateTimeOffset to timestamptz only at offset zero. The instant is the same either way.
  internal static object? ToColumnInstant(object? value) =>
    value is DateTimeOffset offset ? offset.ToUniversalTime() : value;

  // The number a document stores for <paramref name="value"/>: a temporal as its microsecond count, an enumeration as
  // its underlying number, an integer as a long (a ulong as a decimal, since no Postgres integer holds every one), and
  // a fractional number as itself.
  internal static object? ToStoredNumber(object? value) => value switch {
    null => null,
    DateTimeOffset offset => CanonicalTemporalFormat.ToEpochMicroseconds(offset),
    DateTime instant => CanonicalTemporalFormat.ToEpochMicroseconds(instant),
    DateOnly day => CanonicalTemporalFormat.ToEpochMicroseconds(day),
    TimeOnly time => CanonicalTemporalFormat.ToMicrosecondsOfDay(time),
    TimeSpan duration => CanonicalTemporalFormat.ToMicroseconds(duration),
    ulong or Enum when Convert.ToDecimal(value, CultureInfo.InvariantCulture) > long.MaxValue =>
      Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    decimal or double or float => value,
    _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
  };

  internal static bool IsTemporal(Type type) =>
    type == typeof(DateTimeOffset) || type == typeof(DateTime) || type == typeof(DateOnly)
    || type == typeof(TimeOnly) || type == typeof(TimeSpan);

  internal static bool IsNumeric(Type type) =>
    type.IsEnum || Type.GetTypeCode(type) is TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16
      or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
      or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;

  // Two conditions on one property name (an outer row and an EXISTS inner row, or a repeated comparison) must bind
  // two parameters: reusing the name let the second value overwrite the first.
  internal static string UniqueName(Dictionary<string, object?> parameters, string name) {
    var candidate = name;
    var n = 0;
    while (parameters.ContainsKey(candidate)) {
      n++;
      candidate = name + "_" + n.ToString(CultureInfo.InvariantCulture);
    }
    return candidate;
  }

  // The value to bind against <paramref name="column"/>. A jsonb extraction is text and takes the text conversion
  // below. A physical column binds the scalar its column stores (an enum as its number). The id
  // column is a real uuid: Postgres refuses `uuid = text` outright (42883), so the guid goes through as itself
  // and the driver types the parameter. A guid arriving as text is parsed rather than passed along, because a
  // caller comparing an id to a string means the id.
  /// <summary>
  /// The column's SQL, reading an absent document key as the member's declared default so that equality and
  /// <c>IN</c> select the same rows the in-memory replay does (#1044). A document written before the member existed
  /// has no key for it: deserialization gives the replay the default, while the raw document gives SQL
  /// <c>NULL</c>, and <c>NULL &lt;&gt; 'x'</c>, <c>NULL = 'x'</c> and <c>NULL IN (…)</c> are all <c>NULL</c>, so
  /// every such row silently drops out of the cohort. Left alone where there is nothing to disagree about: a
  /// physical column is filled when it is added (#1021), the row id always exists, and a member with no declared
  /// default already reads as null in both places.
  /// </summary>
  internal static string WithDeclaredDefault(
      in MemberRead column, string prefix, Dictionary<string, object?> parameters) =>
    Coalesce(column.Sql, BindAbsentAs(column, prefix, parameters));

  internal static object? Bind(object? value, in MemberRead column) => column switch {
    { Physical: { } field } => CollectivePhysicalColumns.ColumnValue(field, value),
    { Kind: MemberReadKind.Uuid } => value switch {
      null => null,
      Guid g => g,
      string text when Guid.TryParse(text, out var parsed) => parsed,
      _ => throw new NotSupportedException(
        $"A predicate on the row id compares it with '{TypeNameFormatter.ForLog(value.GetType())}'. The id column is a uuid, so the " +
        "value has to be a Guid, or a string that parses as one."),
    },
    // An id binds as its Guid; a Guid compared with an id (which converts to one implicitly) binds as itself.
    { Kind: MemberReadKind.StrongId } => value is IWhizbangId id ? id.ToGuid() : value,
    { Kind: MemberReadKind.RowColumn } => ToColumnInstant(value),
    // A char binds as its text whether it is read through its cast or not; the placeholder carries the cast.
    { MemberType: var member } when IsChar(member!) => ToCharText(value),
    { Kind: MemberReadKind.JsonTyped } => ToStoredScalar(value),
    _ => ToJsonbText(value),
  };

  // A char is stored as the one-character string it is (#2954). C# compares two chars as their code points, so a
  // comparison carries the code point, as whatever integer type the author wrote; Contains carries the chars.
  internal static string? ToCharText(object? value) => value switch {
    null or char => ToJsonbText(value),
    _ => ((char)Convert.ToInt32(value, CultureInfo.InvariantCulture)).ToString(),
  };

  // The scalar a typed read compares with: a bool and a Guid as themselves, a strong id compared with a Guid member as its
  // Guid, and a number or a temporal as the number the document stores.
  internal static object? ToStoredScalar(object? value) => value switch {
    bool or Guid => value,
    IWhizbangId id => id.ToGuid(),
    _ => ToStoredNumber(value),
  };

  // The text a jsonb `->>` extraction yields for <paramref name="value"/>, so the bound parameter compares
  // equal to `data->>'X'` / `scope->>'X'`. Only enums need special handling: EF's ComplexProperty().ToJson()
  // stores a plain enum as its underlying NUMBER (the default mapping), so its `->>` text is e.g. "1", while
  // `enumValue.ToString()` is the NAME ("Draft") and would never match. Strings, Guids (stored as a JSON
  // string → `->>` gives the guid text), and numeric/bool scalars already round-trip through ToString().
  // (A perspective that maps an enum to text via .HasConversion&lt;string&gt;() would need SpecKind = RawSql.)
  internal static string? ToJsonbText(object? value) => value switch {
    null => null,
    Enum e => Convert.ToInt64(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
    _ => value.ToString(),
  };

  // A key of a jsonb column cast to its member's store type, in the form an [Indexed] member's index is built over:
  // ((c ->> 'k')::integer).
  internal static string TypedRead(string column, string jsonKey, string storeType) =>
    $"(({column} ->> '{jsonKey}')::{storeType})";

  /// <summary>
  /// The PostgreSQL type a member's stored value is compared as, or null for a member compared as text: the cast an
  /// <c>[Indexed]</c> member's index is built over, type for type (<c>JsonIndexDiscovery.CastFor</c>). A number is read
  /// as the integer or floating type of its width, an enumeration as its underlying number's, a Guid as a uuid, a bool
  /// as a boolean, a char as <c>character(1)</c>, and a temporal as the bigint microsecond count it is stored as. A
  /// string, and a type no index can be built for (an unsigned long, say), stays text. <c>CollectiveJsonIndexUsageTests</c> fails when the two drift.
  /// </summary>
  internal static string? StoreTypeOf(Type memberType) {
    var type = Nullable.GetUnderlyingType(memberType) ?? memberType;
    if (type.IsEnum) {
      type = Enum.GetUnderlyingType(type);
    }
    if (type == typeof(Guid)) {
      return "uuid";
    }
    if (IsTemporal(type)) {
      return "bigint";
    }
    return Type.GetTypeCode(type) switch {
      TypeCode.Boolean => "boolean",
      TypeCode.Char => CHAR_STORE_TYPE,
      TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 => "smallint",
      TypeCode.Int32 or TypeCode.UInt16 => "integer",
      TypeCode.Int64 or TypeCode.UInt32 => "bigint",
      TypeCode.Decimal => "numeric",
      TypeCode.Single => "real",
      TypeCode.Double => "double precision",
      _ => null,
    };
  }

  // Whether a member's type is a strong id, nullable or not.
  internal static bool IsStrongId(Type type) =>
    typeof(IWhizbangId).IsAssignableFrom(Nullable.GetUnderlyingType(type) ?? type);

  // A strong id at a key of a jsonb column, read in either stored form as a uuid:
  // ((CASE WHEN (c ->> 'k') LIKE '{%' THEN jsonb_extract_path_text((c ->> 'k')::jsonb, 'Value') ELSE (c ->> 'k') END)::uuid).
  // The expression an [Indexed] strong id's index is built over, kept identical to the schema's: StrongIdJsonIndexUsageTests
  // plans each comparison against that index and compares the recorded path with the schema's expression.
  internal static string StrongIdRead(string column, string jsonKey) {
    var text = $"({column} ->> '{jsonKey}')";
    return $"((CASE WHEN {text} LIKE '{{%' THEN jsonb_extract_path_text({text}::jsonb, 'Value') ELSE {text} END)::uuid)";
  }

  /// <summary>
  /// A member compared with a value (<c>=</c> or <c>&lt;&gt;</c>), with C#'s answer for a null on either side and for a
  /// member that reads an absent key as its declared default.
  /// </summary>
  internal static string CompareWithValue(
      in MemberRead column, string op, object? value, bool negated, string prefix, Dictionary<string, object?> parameters) {
    if (!negated && column.AbsentAs is { } absent) {
      return _defaultedCompare(column, absent, op, value, prefix, parameters);
    }
    var columnSql = WithDeclaredDefault(column, prefix, parameters);

    // A null comparand is a null test, not a bound value. Binding it gives `x = NULL`, which is NULL for every row,
    // so no collective filter could test for null at all. Through ->> an absent key and an explicit JSON null both
    // read as SQL NULL (the same collapse deserialization makes), so IS NULL asks what the replay asks.
    if (value is null && (op == "=" || op == "<>")) {
      return columnSql + (op == "=" ? " IS NULL" : " IS NOT NULL");
    }

    var paramName = UniqueName(parameters, $"{prefix}_{column.PropName.ToLowerInvariant()}");
    parameters[paramName] = Bind(value, column);
    var comparison = columnSql + " " + op + " " + Placeholder(column, paramName);
    if (CanReadNull(column)) {
      // C# compares a null by value and SQL as unknown (#3000). null != v is true, so the null rows are added beside
      // the inequality; under a NOT, x = v is made false for a null before it is negated. A plain x = v outside a NOT
      // is exact as it stands and is the form an index answers, so it is left alone.
      if (op == "<>") {
        comparison = OrAbsent(comparison, column.Sql);
      } else if (negated) {
        comparison = COALESCE_OPEN + comparison + ", FALSE)";
      }
    }
    return comparison;
  }

  /// <summary>
  /// An equality on a member that reads an absent key as a known value, written over the member's own read, the
  /// expression its <c>[Indexed]</c> index is built over, so the index answers it (#2953). Both the known value and
  /// the compared one are in hand when the SQL is built, so whether an absent key satisfies the equality is decided
  /// here: <c>OR &lt;read&gt; IS NULL</c> is added exactly when it does, which selects the rows
  /// <c>COALESCE(&lt;read&gt;, @default)</c> selected. A null test cannot hold for such a member, which is never null.
  /// </summary>
  private static string _defaultedCompare(
      in MemberRead column, object absent, string op, object? value, string prefix, Dictionary<string, object?> parameters) {
    if (value is null) {
      return op == "=" ? "FALSE" : "TRUE";
    }

    var paramName = UniqueName(parameters, $"{prefix}_{column.PropName.ToLowerInvariant()}");
    var bound = Bind(value, column);
    parameters[paramName] = bound;
    var comparison = column.Sql + " " + op + " " + Placeholder(column, paramName);
    return Holds(op, CompareKnown(Bind(absent, column)!, bound))
      ? OrAbsent(comparison, column.Sql)
      : comparison;
  }

  /// <summary>
  /// An ordered column compared with a value, the operands in their written order. A column that reads an absent key
  /// or a NULL as a known value (a declared default, or a <c>??</c> fallback) is compared through its own read, the expression
  /// its index is built over, with <c>OR &lt;read&gt; IS NULL</c> added exactly when the known value satisfies the
  /// comparison (#2953); under a negation the read is coalesced instead.
  /// </summary>
  internal static string OrderAgainstValue(
      in OrderedRead column, string op, object? value, bool columnOnLeft, bool negated, string prefix,
      Dictionary<string, object?> parameters) {
    var read = negated ? Coalesce(column.Sql, BindOrderedAbsentAs(column, prefix, parameters)) : column.Sql;
    var placeholder = BindOrderedConstant(column, value, "", prefix, parameters);
    var comparison = columnOnLeft ? read + " " + op + " " + placeholder : placeholder + " " + op + " " + read;
    if (negated || column.AbsentAs is not { } absent) {
      return comparison;
    }

    // The known value stands where the column does: on the right, the comparison runs from the value to it.
    var known = CompareKnown(ToStoredNumber(absent)!, ToStoredNumber(value));
    var written = columnOnLeft ? known : -known;
    return Holds(op, written) ? OrAbsent(comparison, column.Sql) : comparison;
  }

  /// <summary>
  /// A member as an ordering operand: refused for the row id, which PostgreSQL and .NET order differently, and for a
  /// member that is neither numeric, an enumeration nor a temporal; otherwise its scale and the value it reads an absent
  /// key as.
  /// </summary>
  /// <param name="column">The member.</param>
  /// <param name="modelName">The model's name, for the refusal.</param>
  internal static OrderedRead Ordered(in MemberRead column, string modelName) {
    if (column.Kind == MemberReadKind.Uuid) {
      throw new NotSupportedException(
        "A collective predicate cannot order the row id. Postgres orders a uuid by its bytes and .NET orders a Guid by " +
        "its fields, so the SQL apply and the in-memory replay would disagree. Compare the id for equality, or order " +
        "on a numeric or temporal field.");
    }

    var type = Nullable.GetUnderlyingType(column.MemberType!) ?? column.MemberType!;
    var temporal = IsTemporal(type);
    if (!temporal && !IsNumeric(type)) {
      throw new NotSupportedException(
        $"{modelName}.{column.PropName} is {TypeNameFormatter.ForLog(type)}. A collective ordering comparison needs a numeric, " +
        "enumeration or temporal (DateTime, DateTimeOffset, DateOnly, TimeOnly, TimeSpan) member.");
    }
    var scale = OrderingScale.Number;
    if (temporal) {
      scale = column.Kind is MemberReadKind.Physical or MemberReadKind.RowColumn ? OrderingScale.ColumnTemporal : OrderingScale.StoredMicroseconds;
    }
    // A member that declares a default reads an absent key as it (#1044). Without it one member answers two ways about
    // the same absent row: equality selects it and < does not.
    return new OrderedRead(column.Sql, column, scale, column.AbsentAs);
  }

  /// <summary>
  /// A member's membership in a list of values (<c>IN</c>), with a listed null as a null test beside the list (#2998)
  /// and a member's declared default answering for its absent keys (#2953).
  /// </summary>
  internal static string Membership(
      in MemberRead item, System.Collections.IEnumerable values, bool negated, string prefix,
      Dictionary<string, object?> parameters) {
    // Outside a negation a member that reads an absent key as a known value is compared through its own read, the
    // expression its index is built over, and its absent keys are added when the known value is in the list (#2953).
    var expand = !negated && item.AbsentAs is not null;
    var known = expand ? Bind(item.AbsentAs, item)! : null;
    var names = _bindListed(item, values, known, prefix, parameters, out var absentListed, out var nullListed);

    // A member that reads a NULL as null matches a listed null; one with a declared default never reads as null.
    var nullable = item.AbsentAs is null;
    var read = expand ? item.Sql : WithDeclaredDefault(item, prefix, parameters);
    if (names.Count == 0 && nullListed && nullable) {
      return item.Sql + " IS NULL";
    }
    var membership = read + " IN (" + (names.Count == 0 ? "NULL" : string.Join(", ", names)) + ")";
    if (absentListed || (nullListed && nullable)) {
      membership = OrAbsent(membership, item.Sql);
    }
    // Under a NOT, membership that can be NULL (a NULL read, or IN (NULL)) is made false before it is negated: C#'s
    // !wanted.Contains(x) is true for a value it does not list, SQL's NOT (NULL) is NULL and drops the row (#2998).
    return negated && (nullable || names.Count == 0) ? COALESCE_OPEN + membership + ", FALSE)" : membership;
  }

  // Binds each listed value against the member and returns their placeholders, noting whether the list holds a null and
  // whether it holds the value an absent key reads as.
  private static List<string> _bindListed(
      in MemberRead item, System.Collections.IEnumerable values, object? known, string prefix,
      Dictionary<string, object?> parameters, out bool absentListed, out bool nullListed) {
    absentListed = false;
    nullListed = false;
    var names = new List<string>();
    foreach (var v in values) {
      var bound = Bind(v, item);
      // IN never matches a NULL, so a listed null is never bound into it: it is a null test beside the list (#2998).
      if (bound is null) {
        nullListed = true;
        continue;
      }
      var name = UniqueName(parameters, $"{prefix}_{item.PropName.ToLowerInvariant()}_{names.Count}");
      parameters[name] = bound;
      absentListed |= known is not null && Holds("=", CompareKnown(known, bound));
      names.Add(Placeholder(item, name));
    }
    return names;
  }

  /// <summary>
  /// A key of a jsonb column (<c>data</c> or <c>scope</c>) as SQL reads it, and the expression an index over it would be
  /// built on. A strong id is read in either stored form as a uuid, term for term the way Entity Framework reads one
  /// (StrongIdToleranceRewriter) and an <c>[Indexed]</c> strong id's index is built (JsonIndexSql.Expression), so the
  /// index answers the comparison (#2560). A member with a store type is read through the cast an <c>[Indexed]</c>
  /// member's index is built over, for an equality and an ordering alike (#2823). Any other member is text; an ordering
  /// reads it as a number, and it is that expression an index would have to carry.
  /// </summary>
  /// <param name="qualifier">The row's qualifier: empty, a table name and a dot, or an alias and a dot.</param>
  /// <param name="column">The jsonb column.</param>
  /// <param name="jsonKey">The key, the member's serialized name.</param>
  /// <param name="propName">The member's name, which bound parameters are named after.</param>
  /// <param name="memberType">The member's type.</param>
  /// <param name="numeric">Whether the read is an ordering operand.</param>
  /// <param name="indexExpression">The unqualified read, the expression an index over it is built on.</param>
  internal static MemberRead DocumentRead(
      string qualifier, string column, string jsonKey, string propName, Type memberType, bool numeric,
      out string indexExpression) {
    if (!numeric && IsStrongId(memberType)) {
      indexExpression = StrongIdRead(column, jsonKey);
      return new MemberRead(StrongIdRead(qualifier + column, jsonKey), propName, MemberReadKind.StrongId, MemberType: memberType);
    }

    if (StoreTypeOf(memberType) is { } storeType) {
      indexExpression = TypedRead(column, jsonKey, storeType);
      return new MemberRead(
        TypedRead(qualifier + column, jsonKey, storeType), propName, MemberReadKind.JsonTyped, MemberType: memberType);
    }

    var unqualified = numeric ? $"({column}->>'{jsonKey}')::numeric" : $"{column}->>'{jsonKey}'";
    indexExpression = unqualified;
    var columnSql = numeric ? $"({qualifier}{column}->>'{jsonKey}')::numeric" : $"{qualifier}{unqualified}";
    return new MemberRead(columnSql, propName, MemberReadKind.JsonText, MemberType: memberType);
  }

  /// <summary>A <c>[PhysicalField]</c> column as SQL reads it: the quoted column, qualified for its row.</summary>
  internal static MemberRead PhysicalRead(string qualifier, PerspectivePhysicalField field, string propName, Type memberType) =>
    new(qualifier + CollectivePhysicalColumns.Quote(field.ColumnName), propName, MemberReadKind.Physical, field, memberType);

  /// <summary>The row's <c>id</c> column, qualified for its row.</summary>
  internal static MemberRead RowIdRead(string qualifier) => new($"{qualifier}id", "id", MemberReadKind.Uuid);

  /// <summary>A column of the row itself (a timestamp, the version), compared as its own type.</summary>
  /// <param name="sql">The qualified column.</param>
  /// <param name="propName">The name bound parameters are named after.</param>
  /// <param name="type">The column's type.</param>
  internal static MemberRead RowColumnRead(string sql, string propName, Type type) =>
    new(sql, propName, MemberReadKind.RowColumn, MemberType: type);

  /// <summary>
  /// A value that is a JSON text expression of its own rather than a key of a document (a list element, a dictionary
  /// entry's value or key), read the way <see cref="DocumentRead"/> reads a key: a strong id in either stored form as a
  /// uuid, a member with a store type through its cast, anything else as text.
  /// </summary>
  /// <param name="text">The expression that yields the value as text.</param>
  /// <param name="propName">The name bound parameters are named after.</param>
  /// <param name="type">The value's type.</param>
  internal static MemberRead ValueRead(string text, string propName, Type type) {
    var value = "(" + text + ")";
    if (IsStrongId(type)) {
      return new MemberRead(
        $"((CASE WHEN {value} LIKE '{{%' THEN jsonb_extract_path_text({value}::jsonb, 'Value') ELSE {value} END)::uuid)",
        propName, MemberReadKind.StrongId, MemberType: type);
    }
    return StoreTypeOf(type) is { } storeType
      ? new MemberRead($"({value}::{storeType})", propName, MemberReadKind.JsonTyped, MemberType: type)
      : new MemberRead(text, propName, MemberReadKind.JsonText, MemberType: type);
  }
}
