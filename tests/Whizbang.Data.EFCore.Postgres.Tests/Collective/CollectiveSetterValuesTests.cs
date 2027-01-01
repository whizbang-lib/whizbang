// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3055: whether a collective's setters write only immutable values, so a replay may fold every row in the cohort with
/// the values of the one spec it compiled rather than having the handler build each row its own copy. Decided from the
/// static types of the setter arguments in the expression tree, conservatively: anything not known to be immutable keeps
/// each row its own copy.
/// </summary>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveSetterValues.cs</tests>
/// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveSetterValuesTests {
  internal enum Priority { Low, High }

  internal struct Point {
    public int X { get; set; }
  }

  internal sealed record Line(string Key, int Quantity);

  internal sealed class Ticket {
    public string Name { get; set; } = string.Empty;
    public int Total { get; set; }
    public Priority Level { get; set; }
    public List<string>? Tags { get; set; }
    public List<Line>? Lines { get; set; }
  }

  // ===== the types =====

  [Test]
  [Arguments(typeof(string))]
  [Arguments(typeof(bool))]
  [Arguments(typeof(char))]
  [Arguments(typeof(byte))]
  [Arguments(typeof(int))]
  [Arguments(typeof(long))]
  [Arguments(typeof(double))]
  [Arguments(typeof(float))]
  [Arguments(typeof(decimal))]
  [Arguments(typeof(Half))]
  [Arguments(typeof(Int128))]
  [Arguments(typeof(UInt128))]
  [Arguments(typeof(Guid))]
  [Arguments(typeof(DateTime))]
  [Arguments(typeof(DateTimeOffset))]
  [Arguments(typeof(TimeSpan))]
  [Arguments(typeof(DateOnly))]
  [Arguments(typeof(TimeOnly))]
  [Arguments(typeof(Priority))]
  [Arguments(typeof(MessageId))]
  [Arguments(typeof(int?))]
  [Arguments(typeof(Priority?))]
  [Arguments(typeof(MessageId?))]
  public async Task AnImmutableType_IsSharedAsync(Type type) {
    await Assert.That(CollectiveSetterValues.IsImmutable(type)).IsTrue()
      .Because("a value of this type cannot be changed in place, so every row may hold the same one");
  }

  [Test]
  [Arguments(typeof(object))]
  [Arguments(typeof(List<string>))]
  [Arguments(typeof(IEnumerable<string>))]
  [Arguments(typeof(string[]))]
  [Arguments(typeof(Line))]
  [Arguments(typeof(Ticket))]
  [Arguments(typeof(Point))]
  [Arguments(typeof(Point?))]
  [Arguments(typeof(KeyValuePair<string, List<string>>))]
  public async Task AnyOtherType_KeepsEachRowItsOwnCopyAsync(Type type) {
    await Assert.That(CollectiveSetterValues.IsImmutable(type)).IsFalse()
      .Because("a collection, a class, a record or a struct the framework cannot see into may be changed in place");
  }

  // ===== the setters =====

  [Test]
  public async Task SettersOfOnlyImmutableValues_AreSharedAsync() {
    var name = "renamed";
    var level = Priority.High;
    await Assert.That(CollectiveSetterValues.AreImmutable<Ticket>(s => s
        .SetProperty(t => t.Name, name)
        .SetProperty(t => t.Level, level)
        .SetProperty(t => t.Total, t => t.Total + 10)
        .UpsertElement(t => t.Tags, tag => tag, name + "-tag")))
      .IsTrue()
      .Because("every value is a string or an enum; the selectors, the key and the computed setter are quoted lambdas, not values");
  }

  [Test]
  public async Task SettersThatSetNothing_AreSharedAsync() {
    var setters = Expression.Parameter(typeof(ICollectiveSetters<Ticket>), "s");
    await Assert.That(CollectiveSetterValues.AreImmutable(Expression.Lambda<Action<ICollectiveSetters<Ticket>>>(setters, setters)))
      .IsTrue();
  }

  [Test]
  public async Task ACollectionValue_KeepsEachRowItsOwnCopyAsync() {
    var name = "renamed";
    var tags = new List<string> { "a" };
    await Assert.That(CollectiveSetterValues.AreImmutable<Ticket>(s => s.SetProperty(t => t.Name, name).SetProperty(t => t.Tags, tags)))
      .IsFalse()
      .Because("one mutable value among immutable ones is enough: a later apply could change one row's list under another's");
  }

  [Test]
  public async Task ARecordElement_KeepsEachRowItsOwnCopyAsync() {
    var line = new Line("k", 1);
    await Assert.That(CollectiveSetterValues.AreImmutable<Ticket>(s => s.UpsertElement(t => t.Lines, l => l.Key, line)))
      .IsFalse()
      .Because("a record is not known to be immutable without reflection, so it is treated as mutable");
  }

  [Test]
  public async Task SettersBuiltThroughAHelper_KeepEachRowItsOwnCopyAsync() {
    var name = "renamed";
    await Assert.That(CollectiveSetterValues.AreImmutable<Ticket>(s => _name(s, name))).IsFalse()
      .Because("what a helper sets is not in the expression, so nothing says its values are immutable");
  }

  [Test]
  public async Task SettersEndingInAnotherTypesMethod_KeepEachRowItsOwnCopyAsync() {
    Expression<Action<ICollectiveSetters<Ticket>>> chain = s => s.SetProperty(t => t.Name, "x");
    var toString = Expression.Call(chain.Body, typeof(object).GetMethod(nameof(ToString), Type.EmptyTypes)!);
    await Assert.That(CollectiveSetterValues.AreImmutable(Expression.Lambda<Action<ICollectiveSetters<Ticket>>>(toString, chain.Parameters)))
      .IsFalse()
      .Because("only a chain of the setters' own calls is read; anything else is not understood, so it is not shared");
  }

  [Test]
  public async Task ConditionalSetters_KeepEachRowItsOwnCopyAsync() {
    Expression<Action<ICollectiveSetters<Ticket>>> a = s => s.SetProperty(t => t.Name, "a");
    var b = new ReplaceParameter(a.Parameters[0]).Visit(((Expression<Action<ICollectiveSetters<Ticket>>>)(s => s.SetProperty(t => t.Name, "b"))).Body);
    var either = Expression.Condition(Expression.Constant(true), a.Body, b);
    await Assert.That(CollectiveSetterValues.AreImmutable(Expression.Lambda<Action<ICollectiveSetters<Ticket>>>(either, a.Parameters)))
      .IsFalse();
  }

  private static void _name(ICollectiveSetters<Ticket> setters, string name) => setters.SetProperty(t => t.Name, name);

  // Points a second lambda's body at the first lambda's parameter, so the two bodies can be joined in one tree.
  private sealed class ReplaceParameter(ParameterExpression parameter) : ExpressionVisitor {
    protected override Expression VisitParameter(ParameterExpression node) =>
      node.Type == parameter.Type ? parameter : node;
  }
}
