// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated registration of a request-exposed perspective model's members, as a query translates them (#3166):
/// each member's stored key, its shape and what it holds, so the GraphQL SQL provider reads no attribute at run time.
/// </summary>
/// <docs>apis/graphql/filtering</docs>
public class PerspectiveQueryMemberGeneratorTests {
  private const string PREAMBLE = """
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Whizbang.Core;
    using Whizbang.Core.Lenses;
    using Whizbang.Core.Perspectives;

    namespace TestApp;

    [ComposesQueryFromRequest]
    [AttributeUsage(AttributeTargets.Interface)]
    public sealed class SortableAttribute : Attribute { }

    public enum Kind { Alpha, Beta }

    [Flags]
    public enum Access { None = 0, Read = 1 }

    [JsonConverter(typeof(JsonStringEnumConverter<Mood>))]
    public enum Mood { Calm, Loud }

    public readonly struct ThingId(Guid value) : IWhizbangId {
      public Guid ToGuid() => value;
      public bool IsTimeOrdered => true;
      public bool SubMillisecondPrecision => false;
      public DateTimeOffset Timestamp => default;
      public bool Equals(IWhizbangId? other) => other is not null && other.ToGuid() == value;
      public int CompareTo(IWhizbangId? other) => value.CompareTo(other?.ToGuid() ?? Guid.Empty);
    }

    // A strong id as an application declares one: its IWhizbangId implementation is another generator's output, which
    // this generator does not see.
    [WhizbangId]
    public readonly partial struct DeclaredId;

    public sealed class Address {
      public string City { get; init; } = "";
      public int Zip { get; init; }
    }

    public sealed class Line {
      public string Sku { get; init; } = "";
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Circle), "circle")]
    [JsonDerivedType(typeof(Square), 7)]
    public abstract class Shape {
      public string Label { get; init; } = "";
    }

    public sealed class Circle : Shape {
      public double Radius { get; init; }
    }

    public sealed class Square : Shape {
      public double Side { get; init; }
    }

    public sealed class KindConverter : JsonConverter<Kind> {
      public override Kind Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) => Kind.Alpha;
      public override void Write(System.Text.Json.Utf8JsonWriter writer, Kind value, System.Text.Json.JsonSerializerOptions options) => writer.WriteNumberValue(0);
    }

    // Derived types named without a JsonPolymorphic: the discriminator key is the serializer's default. A derived type
    // registered with no discriminator value is not one a document can name, so it is left out.
    [JsonDerivedType(typeof(Cat), "cat")]
    [JsonDerivedType(typeof(Dog))]
    public abstract class Animal {
      public string Name { get; init; } = "";
    }

    public sealed class Cat : Animal {
      public new string Name { get; init; } = "";
      public bool Purrs { get; init; }
    }

    public sealed class Dog : Animal { }

    public sealed class Node {
      public string Name { get; init; } = "";
      public Node? Parent { get; init; }
    }

    [SuppressIndexAdvisory("generator fixture")]
    public class ItemModel {
      [StreamId]
      public Guid Id { get; init; }

      [JsonPropertyName("nm")]
      public string Name { get; init; } = "";

      public int? Count { get; init; }
      public Kind Kind { get; init; }
      public Mood Mood { get; init; }

      [JsonConverter(typeof(JsonStringEnumConverter<Kind>))]
      public Kind NamedKind { get; init; }

      public ThingId Thing { get; init; }
      public DeclaredId Declared { get; init; }
      public DeclaredId? MaybeDeclared { get; init; }
      public DateTimeOffset At { get; init; }
      public Address Address { get; init; } = new();
      public List<string> Tags { get; init; } = [];
      public Line[] Lines { get; init; } = [];
      public Dictionary<string, int> Counts { get; init; } = [];
      public Shape? Shape { get; init; }
      public Node? Tree { get; init; }

      [JsonIgnore]
      public string Hidden { get; init; } = "";

      [JsonIgnore(Condition = JsonIgnoreCondition.Always)]
      public string AlsoHidden { get; init; } = "";

      // Left out only when null, so stored whenever it has a value.
      [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
      public string? Optional { get; init; }

      public static string Static { get; } = "";

      [JsonConverter(typeof(KindConverter))]
      public Kind ConvertedKind { get; init; }

      // Attributes other than a converter, on the member and on the enumeration: stored as its number.
      [JsonPropertyName("acc")]
      public Access Access { get; init; }

      // A converter attribute naming no converter type (an array): stored as its number.
      [JsonConverter(typeof(int[]))]
      public Kind OddKind { get; init; }

      public byte[] Blob { get; init; } = [];
      public dynamic? Anything { get; init; }
      public Animal? Pet { get; init; }
      public string this[int index] => "";
      public string WriteOnly { set { } }
      internal string Internal { get; init; } = "";
    }

    [Sortable]
    public interface IUnrelated;

    [SuppressIndexAdvisory("generator fixture")]
    public class HiddenModel {
      [StreamId]
      public Guid Id { get; init; }
    }
    """;

  private static string _generate(string source) {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveQueryMemberGenerator>(PREAMBLE + Environment.NewLine + source);
    return GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveQueryMemberRegistrations.g.cs") ?? "";
  }

  private const string EXPOSED = """
    [Sortable]
    public interface IItemLens : ILensQuery<ItemModel>;

    [Sortable]
    public interface ISecondItemLens : ILensQuery<ItemModel>;
    """;

  private const string MEMBER = "new global::Whizbang.Core.Perspectives.PerspectiveQueryMember(";
  private const string SHAPE = "global::Whizbang.Core.Perspectives.PerspectiveQueryMemberShape.";

  [Test]
  public async Task AnExposedModel_IsRegisteredAtLoadAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains("PerspectiveQueryMemberRegistry.Register<global::TestApp.ItemModel>(");
    await Assert.That(generated).Contains("ModuleInitializer");
    await Assert.That(generated).DoesNotContain("HiddenModel");
  }

  [Test]
  public async Task AModelNoSurfaceExposes_RegistersNothingAsync() {
    await Assert.That(_generate("")).IsEqualTo("");
  }

  [Test]
  public async Task AMember_IsRegisteredUnderItsStoredKeyAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Name\", \"nm\", typeof(string), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"Id\", \"Id\", typeof(global::System.Guid), " + SHAPE + "Scalar)");
  }

  [Test]
  public async Task ScalarMembers_KeepTheirDeclaredTypeAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Count\", \"Count\", typeof(int?), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"Thing\", \"Thing\", typeof(global::TestApp.ThingId), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"At\", \"At\", typeof(global::System.DateTimeOffset), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"Kind\", \"Kind\", typeof(global::TestApp.Kind), " + SHAPE + "Scalar)");
  }

  [Test]
  public async Task AStrongIdDeclaredWithTheAttribute_IsAScalarBeforeItsImplementationIsGeneratedAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Declared\", \"Declared\", typeof(global::TestApp.DeclaredId), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"MaybeDeclared\", \"MaybeDeclared\", typeof(global::TestApp.DeclaredId?), " + SHAPE + "Scalar)");
  }

  [Test]
  public async Task AnEnumStoredByName_SaysSo_WhetherTheMemberOrTheEnumCarriesTheConverterAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Mood\", \"Mood\", typeof(global::TestApp.Mood), " + SHAPE + "Scalar) { EnumAsName = true }");
    await Assert.That(generated).Contains(MEMBER + "\"NamedKind\", \"NamedKind\", typeof(global::TestApp.Kind), " + SHAPE + "Scalar) { EnumAsName = true }");
  }

  [Test]
  public async Task ANestedObject_CarriesItsMembersAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(
      MEMBER + "\"Address\", \"Address\", typeof(global::TestApp.Address), " + SHAPE + "Composite) { Members = new global::Whizbang.Core.Perspectives.PerspectiveQueryMember[] { "
      + MEMBER + "\"City\", \"City\", typeof(string), " + SHAPE + "Scalar), "
      + MEMBER + "\"Zip\", \"Zip\", typeof(int), " + SHAPE + "Scalar) } }");
  }

  [Test]
  public async Task AListOrAnArray_CarriesItsElementAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(
      MEMBER + "\"Tags\", \"Tags\", typeof(global::System.Collections.Generic.List<string>), " + SHAPE + "List) { Element = "
      + MEMBER + "\"\", \"\", typeof(string), " + SHAPE + "Scalar) }");
    await Assert.That(generated).Contains(
      MEMBER + "\"Lines\", \"Lines\", typeof(global::TestApp.Line[]), " + SHAPE + "List) { Element = "
      + MEMBER + "\"\", \"\", typeof(global::TestApp.Line), " + SHAPE + "Composite) { Members =");
  }

  [Test]
  public async Task ADictionary_CarriesItsValueAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(
      MEMBER + "\"Counts\", \"Counts\", typeof(global::System.Collections.Generic.Dictionary<string, int>), " + SHAPE
      + "Dictionary) { Element = " + MEMBER + "\"\", \"\", typeof(int), " + SHAPE + "Scalar) }");
  }

  [Test]
  public async Task AnAbstractMember_CarriesItsDiscriminatorAndEachSubtypeAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Shape\", \"Shape\", typeof(global::TestApp.Shape), " + SHAPE + "Composite) { Members =");
    // The form Whizbang's serializer stores (MessageJsonContextGenerator): the discriminator property is always "$type"
    // and its value the subtype's simple name, whatever [JsonPolymorphic] and [JsonDerivedType] declare.
    await Assert.That(generated).Contains("Discriminator = \"$type\", Subtypes = new global::Whizbang.Core.Perspectives.PerspectiveQueryMemberSubtype[] { ");
    await Assert.That(generated).Contains("new global::Whizbang.Core.Perspectives.PerspectiveQueryMemberSubtype(\"Circle\", typeof(global::TestApp.Circle), ");
    await Assert.That(generated).Contains("new global::Whizbang.Core.Perspectives.PerspectiveQueryMemberSubtype(\"Square\", typeof(global::TestApp.Square), ");
    await Assert.That(generated).Contains(MEMBER + "\"Radius\", \"Radius\", typeof(double), " + SHAPE + "Scalar)");
  }

  [Test]
  public async Task SubtypesSharingASimpleName_AreStoredUnderTheirFullNamesAsync() {
    var generated = _generate("""
      public static class A { public sealed record Leaf : Tree { public int Weight { get; init; } } }
      public static class B { public sealed record Leaf : Tree { public int Height { get; init; } } }
      [JsonDerivedType(typeof(A.Leaf))]
      [JsonDerivedType(typeof(B.Leaf))]
      [JsonDerivedType(typeof(Branch))]
      public abstract record Tree;
      public sealed record Branch : Tree;
      [Sortable]
      public interface IForestQuery : ILensQuery<Forest>;
      [SuppressIndexAdvisory("generator fixture")]
      public sealed class Forest { [StreamId] public Guid Id { get; init; } public Tree? Tree { get; init; } }
      """);

    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"TestApp.A.Leaf\", typeof(global::TestApp.A.Leaf), ");
    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"TestApp.B.Leaf\", typeof(global::TestApp.B.Leaf), ");
    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"Branch\", typeof(global::TestApp.Branch), ");
  }

  [Test]
  public async Task AnAbstractOrNonPublicSubtype_IsLeftOut_AsTheSerializerLeavesItOutAsync() {
    var generated = _generate("""
      [JsonDerivedType(typeof(Concrete))]
      [JsonDerivedType(typeof(Partial))]
      [JsonDerivedType(typeof(Hidden))]
      public abstract record Root;
      public sealed record Concrete : Root;
      public abstract record Partial : Root;
      internal sealed record Hidden : Root;
      [Sortable]
      public interface IHolderQuery : ILensQuery<Holder>;
      [SuppressIndexAdvisory("generator fixture")]
      public sealed class Holder { [StreamId] public Guid Id { get; init; } public Root? Root { get; init; } }
      """);

    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"Concrete\", typeof(global::TestApp.Concrete), ");
    await Assert.That(generated).DoesNotContain("typeof(global::TestApp.Partial)");
    await Assert.That(generated).DoesNotContain("typeof(global::TestApp.Hidden)");
  }

  [Test]
  public async Task ARecursiveType_EndsWhereItMeetsItselfAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(
      MEMBER + "\"Parent\", \"Parent\", typeof(global::TestApp.Node), " + SHAPE + "Composite)");
  }

  [Test]
  public async Task IgnoredAndStaticMembers_AreNotRegisteredAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).DoesNotContain("\"Hidden\"");
    await Assert.That(generated).DoesNotContain("\"AlsoHidden\"");
    await Assert.That(generated).Contains(MEMBER + "\"Optional\", \"Optional\", typeof(string), " + SHAPE + "Scalar)");
    await Assert.That(generated).DoesNotContain("\"Static\"");
  }

  [Test]
  public async Task AModelTwoSurfacesExpose_IsRegisteredOnceAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated.Split("Register<global::TestApp.ItemModel>(").Length - 1).IsEqualTo(1);
  }

  [Test]
  public async Task AnEnumWithAnotherConverter_IsStoredAsItsNumberAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"ConvertedKind\", \"ConvertedKind\", typeof(global::TestApp.Kind), " + SHAPE + "Scalar),");
  }

  [Test]
  public async Task AnEnumWithoutAStringConverter_IsStoredAsItsNumber_WhateverOtherAttributesItCarriesAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Access\", \"acc\", typeof(global::TestApp.Access), " + SHAPE + "Scalar),");
    await Assert.That(generated).Contains(MEMBER + "\"OddKind\", \"OddKind\", typeof(global::TestApp.Kind), " + SHAPE + "Scalar),");
  }

  [Test]
  public async Task BytesAndADynamicMember_AreSingleValuesAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains(MEMBER + "\"Blob\", \"Blob\", typeof(byte[]), " + SHAPE + "Scalar)");
    await Assert.That(generated).Contains(MEMBER + "\"Anything\", \"Anything\", typeof(object), " + SHAPE + "Scalar)");
  }

  [Test]
  public async Task DerivedTypesWithoutAPolymorphicAttribute_UseTheDefaultDiscriminator_AndEveryDerivedTypeAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).Contains("Discriminator = \"$type\"");
    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"Cat\", typeof(global::TestApp.Cat), ");
    // A derived type declared without a discriminator is stored under its simple name too.
    await Assert.That(generated).Contains("PerspectiveQueryMemberSubtype(\"Dog\", typeof(global::TestApp.Dog), ");
  }

  [Test]
  public async Task AMemberAHidingMemberReplaces_IsRegisteredOnceAsync() {
    var generated = _generate(EXPOSED);
    var cat = generated[generated.IndexOf("PerspectiveQueryMemberSubtype(\"Cat\"", StringComparison.Ordinal)..];
    cat = cat[..cat.IndexOf("})", StringComparison.Ordinal)];

    await Assert.That(cat.Split("\"Name\", \"Name\"").Length - 1).IsEqualTo(1);
    await Assert.That(cat).Contains("\"Purrs\"");
  }

  [Test]
  public async Task IndexersWriteOnlyAndNonPublicMembers_AreNotRegisteredAsync() {
    var generated = _generate(EXPOSED);

    await Assert.That(generated).DoesNotContain("\"this[]\"");
    await Assert.That(generated).DoesNotContain("\"Item\"");
    await Assert.That(generated).DoesNotContain("\"WriteOnly\"");
    await Assert.That(generated).DoesNotContain("\"Internal\"");
  }

  [Test]
  public async Task AnExposureOnSomethingThatIsNotALens_RegistersNothingAsync() {
    await Assert.That(_generate("")).DoesNotContain("IUnrelated");
    await Assert.That(_generate("")).IsEqualTo("");
  }

  [Test]
  public async Task TheRegistration_CompilesAsync() {
    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<PerspectiveQueryMemberGenerator>(PREAMBLE + Environment.NewLine + EXPOSED);

    await Assert.That(errors).IsEmpty();
  }
}
