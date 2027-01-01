// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The perspective-runner generator carries a perspective's soft-delete declarations into <c>[ModuleInitializer]</c>
/// registrations (#3063): a <c>[DeletedLives]</c> on the perspective registers its retention and archive time for the
/// model, and a <c>[SoftDeleteMarker]</c> on a model member (or a base type's) registers the stored name the document
/// keeps it under and whether it is a flag or a timestamp, and makes the runner keep lives. Both are found by simple
/// name, so a consumer's own attribute of the same name that does not take the retention is ignored.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerGenerator.cs</code-under-test>
public class PerspectiveRunnerGeneratorSoftDeleteTests {
  private const string RETENTION = "global::Whizbang.Core.Perspectives.PerspectiveSoftDeleteRetention.Register(";
  private const string MARKER = "global::Whizbang.Core.Perspectives.PerspectiveSoftDeleteMarkers.Register(";

  private static string _source(string perspectiveAttribute = "", string modelMembers = "", string modelBase = "", string extraTypes = "") => $$"""
using System;
using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace TestNamespace {
  public record OrderPlaced : IEvent {
    [StreamId]
    public Guid OrderId { get; init; }
  }

  public record OrderBase {
{{modelBase}}
  }

  public record OrderModel : OrderBase {
    [StreamId]
    public Guid OrderId { get; init; }
{{modelMembers}}
  }

{{extraTypes}}

  {{perspectiveAttribute}}
  public class OrderPerspective : IPerspectiveFor<OrderModel, OrderPlaced> {
    public OrderModel Apply(OrderModel currentData, OrderPlaced @event) => currentData;
  }
}
""";

  private static string _runner(string source) {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(source);
    return GeneratorTestHelper.GetRunnerSource(result, "OrderPerspectiveRunner.g.cs")!;
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ADeletedLivesDeclaration_RegistersItsRetentionAndArchiveTime_ForTheModelAsync() {
    var runner = _runner(_source("[DeletedLives(DeletedLivesRetention.ArchiveSeparately, ArchiveAfterDays = 7)]"));

    await Assert.That(runner).Contains("internal static void _registerDeletedLives()");
    await Assert.That(runner).Contains(RETENTION + "typeof(global::TestNamespace.OrderModel), (global::Whizbang.Core.Perspectives.DeletedLivesRetention)1, 7);");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ADeletedLivesDeclaration_NamingNoArchiveTime_RegistersNoneOfItsOwnAsync() {
    var runner = _runner(_source("[DeletedLives(DeletedLivesRetention.KeepUntilStreamArchived)]"));

    await Assert.That(runner).Contains(RETENTION + "typeof(global::TestNamespace.OrderModel), (global::Whizbang.Core.Perspectives.DeletedLivesRetention)0, -1);")
      .Because("-1 takes the consumer's archive time");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task NoDeclaration_RegistersNoRetention_AndAConsumersOwnSameNamedAttributeIsIgnoredAsync() {
    // A consumer's own DeletedLives attributes: one takes no argument, one takes text; neither is the framework's.
    const string OWN = """
  [AttributeUsage(AttributeTargets.Class)]
  public sealed class DeletedLivesAttribute : Attribute {
    public DeletedLivesAttribute() { }
    public DeletedLivesAttribute(string note) { }
  }
""";
    var none = _runner(_source());
    var ownNoArgument = _runner(_source("[TestNamespace.DeletedLives]", extraTypes: OWN));
    var ownText = _runner(_source("[TestNamespace.DeletedLives(\"keep\")]", extraTypes: OWN));

    await Assert.That(none).DoesNotContain("_registerDeletedLives");
    await Assert.That(ownNoArgument).DoesNotContain("_registerDeletedLives").Because("an attribute with no retention declares none");
    await Assert.That(ownText).DoesNotContain("_registerDeletedLives").Because("an attribute whose argument is not a retention declares none");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task AFlagMarker_UnderItsJsonName_IsRegisteredAsAFlag_AndTheRunnerKeepsLivesAsync() {
    var runner = _runner(_source(modelMembers: """
    [SoftDeleteMarker]
    [JsonPropertyName("is_gone")]
    public bool IsDeleted { get; init; }
"""));

    await Assert.That(runner).Contains("internal static void _registerSoftDeleteMarker()");
    await Assert.That(runner).Contains(MARKER + "\"TestNamespace.OrderPerspective\", typeof(global::TestNamespace.OrderModel), \"is_gone\", true);")
      .Because("the document stores the member under its JSON name, and a flag is deleted when true");
    await Assert.That(runner).Contains("KeepsLives = true,")
      .Because("a model with a pre-upgrade marker can leave a stream with a deleted record and no live one");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ATimestampMarkerField_OnABaseType_IsRegisteredUnderItsMemberNameAsATimestampAsync() {
    var runner = _runner(_source(modelBase: """
    [SoftDeleteMarker]
    public DateTimeOffset? DeletedAt;
"""));

    await Assert.That(runner).Contains(MARKER + "\"TestNamespace.OrderPerspective\", typeof(global::TestNamespace.OrderModel), \"DeletedAt\", false);")
      .Because("a base type's field is found, stored under its own name, and a timestamp is deleted when set");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task NoMarker_RegistersNone_AndAPlainPerspectiveDoesNotKeepLivesAsync() {
    var runner = _runner(_source(modelMembers: """
    public string Name { get; init; } = "";
    public void Rename() { }
"""));

    await Assert.That(runner).DoesNotContain("_registerSoftDeleteMarker");
    await Assert.That(runner).DoesNotContain("KeepsLives = true,");
  }
}
