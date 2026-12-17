// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// A lens's default filter (<see cref="GraphQLLensAttribute.DefaultFilter"/>, #3180): a <c>where</c> literal ANDed with
/// whatever the request filters, before either engine reads the request's filter, so the lens never returns a row the
/// default excludes. One mechanism for both engines: the request's <c>where</c> argument is replaced by
/// <c>{ and: [default, request] }</c>, which Entity Framework Core's LINQ path and Whizbang's SQL engine each translate.
/// </summary>
/// <docs>apis/graphql/lens-integration#default-filter</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public static class WhizbangLensDefaultFilter {
  /// <summary>The middleware for a lens field's default filter.</summary>
  /// <param name="literal">The default filter, a GraphQL object literal over the lens's row filter type.</param>
  /// <param name="argumentName">The filter argument; <c>where</c>.</param>
  /// <returns>The middleware.</returns>
  /// <exception cref="SyntaxException">The literal is not GraphQL; reported when the schema is built.</exception>
  /// <exception cref="ArgumentException">The literal is not an object.</exception>
  public static FieldMiddleware Create(string literal, string argumentName = "where") {
    ArgumentException.ThrowIfNullOrWhiteSpace(literal);
    var parsed = Utf8GraphQLParser.Syntax.ParseValueLiteral(literal) as ObjectValueNode
      ?? throw new ArgumentException($"A lens's default filter is an object literal over its row filter type; '{literal}' is not.", nameof(literal));

    return next => context => {
      var argument = context.Selection.Field.Arguments[argumentName];
      var requested = context.ArgumentLiteral<IValueNode>(argumentName);
      IValueNode combined = requested is NullValueNode
        ? parsed
        : new ObjectValueNode(new ObjectFieldNode("and", new ListValueNode(parsed, requested)));
      context.ReplaceArgument(argumentName, new ArgumentValue(argument, ValueKind.Object, isFullyCoerced: false, isDefaultValue: false, value: null, combined));
      return next(context);
    };
  }
}
