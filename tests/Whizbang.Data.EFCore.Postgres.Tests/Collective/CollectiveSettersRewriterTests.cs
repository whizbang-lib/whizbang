// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Linq.Expressions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Data.EFCore.Postgres.Collective;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// Verifies <see cref="CollectiveSettersRewriter.CollectAssignments{TModel}"/>
/// walks the spec's model-level <c>SetProperty</c> calls and returns one
/// <see cref="CollectiveSettersRewriter.CollectiveSetterAssignment"/> per
/// mutated property, pre-serialized to the exact JSON text the jsonb column
/// stores. The adapter feeds these into a nested
/// <c>jsonb_set(data, '{PathName}', @value::jsonb)</c> UPDATE — one raw path
/// for every mapping (complex-JSON, scalar/polymorphic, null setters).
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveSettersRewriterTests {

  // ── Constant value → single serialized assignment ─────────────────────

  [Test]
  public async Task CollectAssignments_ConstantValue_ProducesSerializedAssignmentAsync() {
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.Status, "Archived");

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments.Count).IsEqualTo(1)
      .Because("One SetProperty call produces exactly one assignment.");
    await Assert.That(assignments[0].PathName).IsEqualTo("Status")
      .Because("The path name is the model property name — it becomes the jsonb_set path element '{Status}'.");
    await Assert.That(assignments[0].JsonValue).IsEqualTo("\"Archived\"")
      .Because("The value is pre-serialized to the JSON text the jsonb column stores; a string becomes a quoted JSON string.");
    await Assert.That(assignments[0].IsNull).IsFalse()
      .Because("A non-null constant is not a JSON null.");
  }

  // ── Multiple chained SetProperty → assignments in source order ─────────

  [Test]
  public async Task CollectAssignments_TwoChainedSetProperty_ProducesTwoAssignmentsAsync() {
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.Status, "Archived")
           .SetProperty(j => j.ViewCount, 0);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments.Count).IsEqualTo(2)
      .Because("Two source SetProperty calls map one-to-one to two assignments.");
    // Collected in source order (receiver visited before the outer call).
    await Assert.That(assignments[0].PathName).IsEqualTo("Status");
    await Assert.That(assignments[1].PathName).IsEqualTo("ViewCount");
    await Assert.That(assignments[1].JsonValue).IsEqualTo("0")
      .Because("An int constant serializes to a bare JSON number.");
  }

  // ── Null value → IsNull assignment (JSON null) ────────────────────────

  [Test]
  public async Task CollectAssignments_NullValue_MarksIsNullAsync() {
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.Status, (string?)null);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments.Count).IsEqualTo(1);
    await Assert.That(assignments[0].IsNull).IsTrue()
      .Because("A null setter must be carried as IsNull so the adapter writes JSON null, which EF Core 10 cannot express against a ComplexProperty().ToJson() sub-property via ExecuteUpdate.");
    await Assert.That(assignments[0].JsonValue).IsEqualTo("null")
      .Because("Null serializes to the JSON null literal.");
  }

  // ── Computed-value SetProperty unsupported (matches Dapper compiler) ───

  [Test]
  public async Task CollectAssignments_ComputedArithmetic_ThrowsNotSupportedAsync() {
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.ViewCount, j => j.ViewCount + 1);

    await Assert.That(() => CollectiveSettersRewriter.CollectAssignments(source))
      .ThrowsExactly<NotSupportedException>()
      .Because("Computed arithmetic (j => j.ViewCount + 1) is still RawSql-only — only property-vs-constant comparisons are compiled.");
  }

  [Test]
  public async Task CollectAssignments_ComputedComparison_ProducesComparisonMetadataAsync() {
    var target = Guid.NewGuid();
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.IsActive, j => j.Id == target);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments).Count().IsEqualTo(1);
    var a = assignments[0];
    await Assert.That(a.PathName).IsEqualTo("IsActive")
      .Because("The target property (the assigned column) is IsActive.");
    await Assert.That(a.Comparison).IsNotNull()
      .Because("A property-vs-constant comparison setter carries comparison metadata for the adapter's to_jsonb(...) shape.");
    await Assert.That(a.Comparison!.ComparedProperty).IsEqualTo("Id");
    await Assert.That(a.Comparison.SqlOperator).IsEqualTo("=");
    await Assert.That(a.JsonValue).IsEqualTo($"\"{target}\"")
      .Because("The RHS constant is serialized with the persistence profile — a Guid as a JSON string — so the jsonb comparison matches how the column stores Id.");
  }

  // ── Empty spec rejection ──────────────────────────────────────────────

  [Test]
  public async Task CollectAssignments_EmptySpec_ThrowsInvalidOperationAsync() {
    var sParam = Expression.Parameter(typeof(ICollectiveSetters<JobModel>), "s");
    var empty = Expression.Lambda<Action<ICollectiveSetters<JobModel>>>(
      Expression.Empty(), sParam);

    await Assert.That(() => CollectiveSettersRewriter.CollectAssignments(empty))
      .ThrowsExactly<InvalidOperationException>()
      .Because("A spec that mutates zero properties translates to a SQL UPDATE with no SET clause — that's a malformed handler.");
  }

  // ── Nested path selector rejection ────────────────────────────────────

  [Test]
  public async Task CollectAssignments_NestedPathSelector_ThrowsNotSupportedAsync() {
    // A two-hop member access (j => j.Nested.Inner) — the visitor must reject it at apply time.
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.Nested.Inner, "x");

    await Assert.That(() => CollectiveSettersRewriter.CollectAssignments(source))
      .ThrowsExactly<NotSupportedException>()
      .Because("Only scalar top-level selectors (j => j.Prop) are supported; nested paths require SpecKind = RawSql.");
  }

  // ── Null source defensive guard ────────────────────────────────────────

  [Test]
  public async Task CollectAssignments_NullSource_ThrowsArgumentNullAsync() {
    await Assert.That(() => CollectiveSettersRewriter.CollectAssignments<JobModel>(null!))
      .ThrowsExactly<ArgumentNullException>();
  }

  // ── Inline test types ──────────────────────────────────────────────────

  [Test]
  public async Task CollectAssignments_ObjectTypedSelector_StillResolvesTheUnderlyingPropertyAsync() {
    // SetProperty infers TProp, so a selector normally arrives unwrapped. Written with an explicit
    // object type argument — which a shared helper or a loop over heterogeneous setters produces —
    // the compiler boxes the value-type access into Convert(j.ViewCount, object). Without stripping
    // that, the body is a UnaryExpression rather than a MemberExpression and the property lookup
    // fails, so a legal call reports that it could not find a property that is plainly there.
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty<object>(j => j.ViewCount, 42);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments.Count).IsEqualTo(1);
    await Assert.That(assignments[0].PathName).IsEqualTo("ViewCount")
      .Because("the boxing conversion is the compiler's, not the caller's intent — the property "
             + "being set is the same one either way, and it is the jsonb path element");
    await Assert.That(assignments[0].JsonValue).IsEqualTo("42")
      .Because("the value survives the boxing as the number it was, not as a quoted string");
  }

  [Test]
  public async Task CollectAssignments_ValueThatCannotBeResolved_SaysWhatToUseInsteadAsync() {
    // Values are read out of the expression tree, which works for a literal or a captured local
    // and cannot work for something the database would have to compute. The failure has to name
    // the alternative: this runs while building an UPDATE, and an operator who only learns that
    // "an expression node kind is unsupported" has no way to know RawSql is the way through.
    Expression<Action<ICollectiveSetters<JobModel>>> source =
      s => s.SetProperty(j => j.Status, string.Concat("a", "b"));

    await Assert.That(() => CollectiveSettersRewriter.CollectAssignments(source))
      .Throws<NotSupportedException>()
      .Because("a value the rewriter cannot read is a hard stop, not something to guess at and "
             + "write into an UPDATE");

    var error = Assert.Throws<NotSupportedException>(
      () => CollectiveSettersRewriter.CollectAssignments(source));
    await Assert.That(error!.Message).Contains("RawSql")
      .Because("the message is the only place the caller is told which spec kind accepts richer "
             + "value sources, and without it the next step is guesswork");
  }

  // ── Strong id → the form the fleet reads (#2518) ──────────────────────

  [Test]
  public async Task CollectAssignments_AStrongIdWhileTheGateIsClosed_IsSerializedInTheObjectFormAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: false);
    var id = TestOrderId.New();
    Expression<Action<ICollectiveSetters<OrderModel>>> source = s => s.SetProperty(o => o.OrderId, id);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments[0].JsonValue).IsEqualTo($$"""{"Value":"{{id.Value}}"}""")
      .Because("an instance of an earlier release reads only the object form until the fleet's gate opens");
  }

  [Test]
  public async Task CollectAssignments_AStrongIdOnceTheGateIsOpen_IsSerializedAsItsUuidStringAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var id = TestOrderId.New();
    Expression<Action<ICollectiveSetters<OrderModel>>> source = s => s.SetProperty(o => o.OrderId, id);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments[0].JsonValue).IsEqualTo($"\"{id.Value}\"");
  }

  [Test]
  public async Task FromHookSetters_AStrongIdWhileTheGateIsClosed_IsSerializedInTheObjectFormAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: false);
    var id = TestOrderId.New();
    Expression<Func<OrderModel, TestOrderId>> selector = o => o.OrderId;

    var assignments = CollectiveSettersRewriter.FromHookSetters([new SetPropertyOp(selector, "OrderId", id, typeof(TestOrderId))]);

    await Assert.That(assignments[0].JsonValue).IsEqualTo($$"""{"Value":"{{id.Value}}"}""");
  }

  [Test]
  public async Task CollectAssignments_InheritedStrongIdOnPolymorphicDerivedModel_IsAcceptedForSetterAndComparisonAsync() {
    using var form = StrongIdDocumentForms.ScopeTo(uuidString: true);
    var id = TestOrderId.New();
    Expression<Action<ICollectiveSetters<DerivedOrderModel>>> source =
      s => s.SetProperty(o => o.OrderId, id)
           .SetProperty(o => o.IsActive, o => o.OrderId == id);

    var assignments = CollectiveSettersRewriter.CollectAssignments(source);

    await Assert.That(assignments.Count).IsEqualTo(2);
    await Assert.That(assignments[0].PathName).IsEqualTo("OrderId");
    await Assert.That(assignments[0].JsonValue).IsEqualTo($"\"{id.Value}\"");
    await Assert.That(assignments[1].Comparison).IsNotNull();
    await Assert.That(assignments[1].Comparison!.ComparedProperty).IsEqualTo("OrderId");
    await Assert.That(assignments[1].Comparison!.ComparesStrongIds).IsTrue();
  }

  private class BaseOrderModel {
    public TestOrderId OrderId { get; }
  }

  private sealed class DerivedOrderModel : BaseOrderModel {
    public bool IsActive { get; }
  }

  private sealed class OrderModel {
    public TestOrderId OrderId { get; }
  }

  private sealed class JobModel {
    public string? Status { get; set; } = string.Empty;
    public int ViewCount { get; }
    public Guid Id { get; }
    public bool IsActive { get; }
    public NestedHolder Nested { get; set; } = new();
  }

  private sealed class NestedHolder {
    public string Inner { get; set; } = string.Empty;
  }
}
