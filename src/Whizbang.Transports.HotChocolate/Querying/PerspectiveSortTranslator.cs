// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data.Sorting;
using HotChocolate.Language;
using HotChocolate.Types;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// Translates a GraphQL <c>order</c> literal over a lens's row sort type into Whizbang's database-neutral ordering terms
/// (#3166), naming each member through the generated member map, in the order the request lists them.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
internal static class PerspectiveSortTranslator {
  /// <summary>The ordering terms an <c>order</c> literal asks for, outermost first.</summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="rowType">The lens's row sort type.</param>
  /// <param name="literal">The literal: a list of objects, or one object.</param>
  /// <returns>The terms.</returns>
  /// <exception cref="GraphQLException">The ordering names a member the engine cannot translate.</exception>
  public static IReadOnlyList<QueryOrder> Translate(Type model, ISortInputType rowType, IValueNode literal) {
    var terms = new List<QueryOrder>();
    var items = literal is ListValueNode list ? list.Items : [literal];
    foreach (var item in items.OfType<ObjectValueNode>()) {
      _object(rowType, item, model, part: null, [], [], terms);
    }
    return terms;
  }

  private static void _object(
      ISortInputType type, ObjectValueNode node, Type model, PerspectiveRowPart? part, IReadOnlyList<PerspectiveQueryMember> path,
      IReadOnlyList<PerspectiveQueryMember> members, List<QueryOrder> terms) {
    foreach (var fieldNode in node.Fields) {
      var field = (ISortField)type.Fields[fieldNode.Name.Value];
      var name = field.Member?.Name ?? throw _untranslatable(field, "it names no member");
      if (part is null) {
        switch (name) {
          case "Data":
            _descend(field, fieldNode.Value, model, PerspectiveRowPart.Data, [],
              PerspectiveQueryMemberRegistry.MembersOf(model) ?? throw _untranslatable(field, $"{Whizbang.Core.TypeNameFormatter.ForLog(model)} has no registered members"), terms);
            continue;
          case "Scope":
            _descend(field, fieldNode.Value, model, PerspectiveRowPart.Scope, [], PerspectiveRowMembers.Scope, terms);
            continue;
          case "Metadata":
            _descend(field, fieldNode.Value, model, PerspectiveRowPart.Metadata, [], PerspectiveRowMembers.Metadata, terms);
            continue;
          default:
            var column = PerspectiveRowMembers.ColumnOf(name) ?? throw _untranslatable(field, "it is not a column of the row");
            terms.Add(new QueryMemberOrder(new QueryMemberPath(PerspectiveRowPart.Row, [], column), _descending(field, fieldNode.Value)));
            continue;
        }
      }

      var member = members.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.Ordinal))
        ?? throw _untranslatable(field, "it is not in the member map");
      PerspectiveQueryMember[] next = [.. path, member];
      if (fieldNode.Value is ObjectValueNode nested) {
        _object((ISortInputType)field.Type.NamedType(), nested, model, part, next, member.Members, terms);
      } else {
        terms.Add(new QueryMemberOrder(new QueryMemberPath(part.Value, next), _descending(field, fieldNode.Value)));
      }
    }
  }

  private static void _descend(
      ISortField field, IValueNode value, Type model, PerspectiveRowPart part, IReadOnlyList<PerspectiveQueryMember> path,
      IReadOnlyList<PerspectiveQueryMember> members, List<QueryOrder> terms) {
    if (value is not ObjectValueNode node) {
      throw _untranslatable(field, "its value is not an object");
    }
    _object((ISortInputType)field.Type.NamedType(), node, model, part, path, members, terms);
  }

  private static bool _descending(ISortField field, IValueNode value) => value switch {
    EnumValueNode { Value: "DESC" } => true,
    EnumValueNode { Value: "ASC" } => false,
    _ => throw _untranslatable(field, "its direction is neither ASC nor DESC"),
  };

  private static GraphQLException _untranslatable(ISortField field, string why) =>
    new(ErrorBuilder.New()
      .SetMessage($"The sort field '{field.Name}' cannot be translated by Whizbang's SQL engine: {why}.")
      .SetCode("WHIZBANG_SQL_UNTRANSLATABLE")
      .Build());
}
