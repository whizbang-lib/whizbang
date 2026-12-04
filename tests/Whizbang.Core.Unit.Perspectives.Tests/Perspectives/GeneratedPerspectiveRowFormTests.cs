// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>A Split read model with one promoted field, for the generated row form (#2774).</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
public record RowFormSplitModel {
  [StreamId]
  public Guid Id { get; init; }

  [PhysicalField]
  public string Lane { get; init; } = "";

  public string Title { get; init; } = "";
}

/// <summary>The event the row-form perspectives apply.</summary>
public record RowFormEvent : IEvent {
  [StreamId]
  public Guid Id { get; init; }
}

/// <summary>A generated perspective over <see cref="RowFormSplitModel"/>.</summary>
public class RowFormSplitPerspective : IPerspectiveFor<RowFormSplitModel, RowFormEvent> {
  public RowFormSplitModel Apply(RowFormSplitModel currentData, RowFormEvent @event) => currentData;
}

/// <summary>
/// The row form a real generated runner registers (#2774), read back through the registry: the values its write takes
/// and the document it stores.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerGenerator.cs</code-under-test>
public class GeneratedPerspectiveRowFormTests {
  [Test]
  public async Task AGeneratedRunner_RegistersItsModelsRowForm_AtModuleLoadAsync() {
    var found = PerspectiveRowForms.TryGet<RowFormSplitModel>(out var form);
    var (document, values) = form!.Of(new RowFormSplitModel { Id = Guid.CreateVersion7(), Lane = "east", Title = "t" });

    await Assert.That(found).IsTrue();
    await Assert.That(values!["lane"]).IsEqualTo("east");
    await Assert.That(document.Lane).IsNull().Because("the Split document leaves the promoted field to its column");
    await Assert.That(document.Title).IsEqualTo("t");
  }
}
