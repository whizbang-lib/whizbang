// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The row form a generated runner registers (#2774): a registered model hands back the document and the physical
/// values its runner writes, stripping only when there are physical values, and any other model has none.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRowForms.cs</code-under-test>
public class PerspectiveRowFormsTests {
  private sealed class SplitModel {
    public string? Lane { get; set; }

    public string Title { get; set; } = "";
  }

  private sealed class PlainModel {
    public string Title { get; set; } = "";
  }

  private sealed class UnregisteredModel;

  private static SplitModel _stripped(SplitModel model) => new() { Title = model.Title };

  [Test]
  public async Task Of_AModelWithPhysicalFields_ReturnsItsValues_AndTheStrippedDocumentAsync() {
    PerspectiveRowForms.Register<SplitModel>(
      static m => new Dictionary<string, object?> { ["lane"] = m.Lane },
      _stripped);
    var model = new SplitModel { Lane = "east", Title = "t" };

    var found = PerspectiveRowForms.TryGet<SplitModel>(out var form);
    var (document, values) = form!.Of(model);

    await Assert.That(found).IsTrue();
    await Assert.That(values!["lane"]).IsEqualTo("east");
    await Assert.That(document.Lane).IsNull().Because("the document is the stripped one the runner stores");
    await Assert.That(document.Title).IsEqualTo("t");
    await Assert.That(model.Lane).IsEqualTo("east").Because("the values were taken before the strip");
  }

  [Test]
  public async Task Of_AModelWithoutPhysicalFields_ReturnsTheModelItself_AndNoValuesAsync() {
    PerspectiveRowForms.Register<PlainModel>(static _ => null,
      static _ => throw new InvalidOperationException("a model with no physical values is never stripped"));
    var model = new PlainModel { Title = "t" };

    PerspectiveRowForms.TryGet<PlainModel>(out var form);
    var (document, values) = form!.Of(model);

    await Assert.That(values).IsNull();
    await Assert.That(document).IsSameReferenceAs(model);
  }

  [Test]
  public async Task TryGet_AModelWithNoRegistration_IsFalseAsync() {
    var found = PerspectiveRowForms.TryGet<UnregisteredModel>(out var form);

    await Assert.That(found).IsFalse();
    await Assert.That(form).IsNull();
  }

  [Test]
  public async Task Register_NullFunctions_ThrowAsync() {
    await Assert.That(() => PerspectiveRowForms.Register<PlainModel>(null!, static m => m)).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveRowForms.Register<PlainModel>(static _ => null, null!)).Throws<ArgumentNullException>();
  }

  // #3179: every store write takes the row from here, so a write outside a runner fills the promoted columns too.
  [Test]
  public async Task RowOf_ARegisteredModel_IsTheRowItsRunnerWritesAsync() {
    PerspectiveRowForms.Register<SplitModel>(
      static m => new Dictionary<string, object?> { ["lane"] = m.Lane },
      _stripped);

    var (document, values) = PerspectiveRowForms.RowOf(new SplitModel { Lane = "west", Title = "t" });

    await Assert.That(values!["lane"]).IsEqualTo("west");
    await Assert.That(document.Lane).IsNull().Because("the document is the stripped one the runner stores");
  }

  [Test]
  public async Task RowOf_AModelNoPerspectiveRegistered_IsTheModelWithNoValuesAsync() {
    var model = new UnregisteredModel();

    var (document, values) = PerspectiveRowForms.RowOf(model);

    await Assert.That(values).IsNull();
    await Assert.That(document).IsSameReferenceAs(model);
  }
}
