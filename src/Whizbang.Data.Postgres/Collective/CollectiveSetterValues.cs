// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Linq.Expressions;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Whether a collective's setters write only immutable values (#3055), so a replay may fold every row in the cohort with
/// the values of the one spec it compiled instead of asking the handler to build each row its own.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why rows build their own.</strong> A value the event carries is written into the row: a list, an element, a
/// class. Rows that shared one such value would share it in place, and a later <c>Apply</c> that changes one row's list
/// would change every other row's. So by default each row in the cohort builds its own spec, from its own copy of the
/// event, which costs most of what folding a collective into a row costs.
/// </para>
/// <para>
/// <strong>When they need not.</strong> A value that cannot be changed in place can be shared: a string, a number, a
/// Boolean, a <see cref="Guid"/>, an enum, a date or time, a strongly typed id, or a nullable of one of them. The decision
/// reads only the static type of each value argument in the setters' expression tree, which the tree already carries: no
/// member is looked up and no code is generated, so it holds under Native AOT. It is conservative: any other type (an
/// <see cref="object"/>, a collection, an array, a record, a struct the framework cannot see into), and setters that are
/// not a plain chain of the setters' own calls, keep each row its own copy.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs</tests>
internal static class CollectiveSetterValues {
  // The immutable value types IsPrimitive and IsEnum do not cover.
  private static readonly FrozenSet<Type> _immutable = new[] {
    typeof(string), typeof(decimal), typeof(Half), typeof(Int128), typeof(UInt128), typeof(Guid),
    typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly),
  }.ToFrozenSet();

  /// <summary>Whether a value of <paramref name="type"/> cannot be changed in place, so every row may hold the same one.</summary>
  /// <param name="type">The static type of a value a setter writes.</param>
  /// <returns>True for the immutable types listed on <see cref="CollectiveSetterValues"/>, or a nullable of one.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs:AnImmutableType_IsSharedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs:AnyOtherType_KeepsEachRowItsOwnCopyAsync</tests>
  internal static bool IsImmutable(Type type) {
    var value = Nullable.GetUnderlyingType(type) ?? type;
    // A generated strongly typed id is a readonly struct over a Guid.
    return value.IsPrimitive || value.IsEnum || _immutable.Contains(value)
      || (value.IsValueType && value.IsAssignableTo(typeof(IWhizbangId)));
  }

  /// <summary>
  /// Whether every value <paramref name="setters"/> writes is of an immutable type: its body is a chain of the setters'
  /// own calls on its parameter, and every argument of each call but a quoted lambda (a selector, an element's key, a
  /// computed setter, which read the row rather than carry a value) is of a type <see cref="IsImmutable"/> accepts.
  /// </summary>
  /// <typeparam name="TModel">The model the setters write.</typeparam>
  /// <param name="setters">A collective spec's setters.</param>
  /// <returns>True when the setters' values may be shared by every row a replay folds them into.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs:SettersOfOnlyImmutableValues_AreSharedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs:ACollectionValue_KeepsEachRowItsOwnCopyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSetterValuesTests.cs:SettersBuiltThroughAHelper_KeepEachRowItsOwnCopyAsync</tests>
  internal static bool AreImmutable<TModel>(Expression<Action<ICollectiveSetters<TModel>>> setters) where TModel : class {
    var node = setters.Body;
    while (node is MethodCallExpression { Object: { } target } call && call.Method.DeclaringType == typeof(ICollectiveSetters<TModel>)) {
      if (!call.Arguments.All(a => a.NodeType == ExpressionType.Quote || IsImmutable(a.Type))) {
        return false;
      }
      node = target;
    }
    return node == setters.Parameters[0];
  }
}
