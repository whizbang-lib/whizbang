// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using HotChocolate;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// The distance metric of a vector ordering in GraphQL: <c>L2</c>, <c>INNER_PRODUCT</c> or <c>COSINE</c> (#3166).
/// </summary>
/// <docs>apis/graphql/query-engines#vector-distance</docs>
public sealed class VectorDistanceMetricType : EnumType<VectorDistanceMetric> {
  /// <inheritdoc/>
  protected override void Configure(IEnumTypeDescriptor<VectorDistanceMetric> descriptor) {
    ArgumentNullException.ThrowIfNull(descriptor);
    descriptor.Name("VectorDistanceMetric");
    descriptor.Description("How the distance between two vectors is measured.");
  }
}

/// <summary>
/// One vector member's distance ordering: the vector to measure from, the metric, and the direction (#3166).
/// </summary>
/// <docs>apis/graphql/query-engines#vector-distance</docs>
public sealed class VectorDistanceInputType : InputObjectType {
  /// <summary>The GraphQL name.</summary>
  public const string NAME = "VectorDistanceInput";

  /// <inheritdoc/>
  protected override void Configure(IInputObjectTypeDescriptor descriptor) {
    ArgumentNullException.ThrowIfNull(descriptor);
    descriptor.Name(NAME);
    descriptor.Description("Orders rows by the distance of a vector member from a vector: nearest first, rows without one last.");
    descriptor.Field(WhizbangVectorDistance.TO).Type<NonNullType<ListType<NonNullType<FloatType>>>>()
      .Description("The vector to measure from; it has the member's dimensions.");
    descriptor.Field(WhizbangVectorDistance.METRIC).Type<VectorDistanceMetricType>()
      .Description("The distance; L2 when left out.");
    descriptor.Field(WhizbangVectorDistance.DESCENDING).Type<BooleanType>()
      .Description("Farthest first, rows without a vector first; false when left out.");
  }
}

/// <summary>
/// Ordering a lens field's rows by vector distance on Whizbang's SQL engine (#3166): the generated field's
/// <c>orderByDistance</c> argument, one entry per vector member, turned into distance orderings ahead of the request's
/// <c>order</c>, which then breaks ties.
/// </summary>
/// <remarks>
/// The middleware sits outside sorting, so it runs once sorting has set the request's order, and prepends to it. It acts
/// only on a Whizbang SQL lens query; a field that resolves to anything else is left as it is.
/// </remarks>
/// <docs>apis/graphql/query-engines#vector-distance</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public static class WhizbangVectorDistance {
  /// <summary>The argument a generated lens field takes.</summary>
  public const string ARGUMENT = "orderByDistance";
  internal const string TO = "to";
  internal const string METRIC = "metric";
  internal const string DESCENDING = "descending";

  /// <summary>The middleware that turns the argument into distance orderings.</summary>
  public static FieldMiddleware Middleware { get; } = next => async context => {
    await next(context).ConfigureAwait(false);
    if (context.Result is IPerspectiveSqlLensQuery query
        && context.ArgumentLiteral<IValueNode>(ARGUMENT) is ObjectValueNode literal) {
      query.Order = [.. Translate(query.ModelType, literal), .. query.Order];
    }
  };

  /// <summary>The distance orderings an <c>orderByDistance</c> literal asks for, in the order it lists them.</summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="literal">The literal: one field per vector member.</param>
  /// <returns>The orderings.</returns>
  /// <exception cref="GraphQLException">A member is not in the member map, or a value is not what the input declares.</exception>
  public static IReadOnlyList<QueryOrder> Translate(Type model, ObjectValueNode literal) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(literal);
    var members = PerspectiveQueryMemberRegistry.MembersOf(model) ?? [];
    var orders = new List<QueryOrder>();
    foreach (var field in literal.Fields) {
      var member = members.FirstOrDefault(m => string.Equals(m.Name, field.Name.Value, StringComparison.OrdinalIgnoreCase))
        ?? throw _refused($"'{field.Name.Value}' is not a member of {Whizbang.Core.TypeNameFormatter.ForLog(model)}");
      if (field.Value is not ObjectValueNode distance) {
        throw _refused($"'{field.Name.Value}' takes an object");
      }
      orders.Add(new QueryVectorDistanceOrder(
        new QueryMemberPath(PerspectiveRowPart.Data, [member]),
        _vector(distance),
        _metric(distance),
        _value(distance, DESCENDING) is BooleanValueNode { Value: true }));
    }
    return orders;
  }

  private static IValueNode? _value(ObjectValueNode node, string name) =>
    node.Fields.FirstOrDefault(f => f.Name.Value == name)?.Value;

  private static float[] _vector(ObjectValueNode node) =>
    _value(node, TO) is ListValueNode list
      ? [.. list.Items.Select(item => item switch {
        FloatValueNode number => float.Parse(number.Value, NumberStyles.Float, CultureInfo.InvariantCulture),
        IntValueNode number => float.Parse(number.Value, NumberStyles.Integer, CultureInfo.InvariantCulture),
        _ => throw _refused("'to' takes numbers"),
      })]
      : throw _refused("'to' takes a list of numbers");

  private static VectorDistanceMetric _metric(ObjectValueNode node) => _value(node, METRIC) switch {
    null or NullValueNode or EnumValueNode { Value: "L2" } => VectorDistanceMetric.L2,
    EnumValueNode { Value: "INNER_PRODUCT" } => VectorDistanceMetric.InnerProduct,
    EnumValueNode { Value: "COSINE" } => VectorDistanceMetric.Cosine,
    var other => throw _refused($"'{other}' is not a distance metric"),
  };

  private static GraphQLException _refused(string why) =>
    new(ErrorBuilder.New()
      .SetMessage($"The orderByDistance argument cannot be translated by Whizbang's SQL engine: {why}.")
      .SetCode("WHIZBANG_SQL_UNTRANSLATABLE")
      .Build());
}
