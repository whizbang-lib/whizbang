// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Which members of a perspective model carry a <c>[JsonPropertyName]</c> Entity Framework ignores: a nested object or a
/// collection of objects, at any depth (#3139). Entity Framework has an attribute convention for a scalar property and
/// none for a complex one, so such a member is stored, read and queried under its C# name by Entity Framework and
/// written under the attribute's name by the atomic upsert.
/// </summary>
/// <docs>operations/diagnostics/whiz813</docs>
public class RenamedComplexMemberDiscoveryTests {
  private static string _modelWith(string members) => $$"""
    using System;
    using System.Collections.Generic;
    using System.ComponentModel.DataAnnotations.Schema;
    using System.Text.Json.Serialization;

    namespace Whizbang.Core { [AttributeUsage(AttributeTargets.Struct)] public sealed class WhizbangIdAttribute : Attribute { } }

    namespace TestApp {
    public class Address { public string Street { get; set; } = ""; }
    public class Line { public string Sku { get; set; } = ""; [JsonPropertyName("pkg")] public Address Package { get; set; } = new(); }
    [Whizbang.Core.WhizbangId] public readonly partial struct OrderId { public Guid Value { get; init; } }
    public sealed class MoneyConverter : JsonConverter<Money> {
      public override Money Read(ref System.Text.Json.Utf8JsonReader r, Type t, System.Text.Json.JsonSerializerOptions o) => new();
      public override void Write(System.Text.Json.Utf8JsonWriter w, Money v, System.Text.Json.JsonSerializerOptions o) { }
    }
    [JsonConverter(typeof(MoneyConverter))] public sealed class Money { public decimal Amount { get; set; } }

    public class Model {
    {{members}}
    }
    }
    """;

  private static string _found(string members) {
    var compilation = _compile(members);
    var model = compilation.GetTypeByMetadataName("TestApp.Model");
    return string.Join(" | ", global::Whizbang.Generators.Shared.Models.RenamedComplexMemberDiscovery.From(model)
      .Select(m => $"{m.Path}={m.JsonName}"));
  }

  /// <summary>The source compiled, failing on any error so a model that did not bind can never pass as "nothing found".</summary>
  private static Microsoft.CodeAnalysis.CSharp.CSharpCompilation _compile(string members) {
    var compilation = GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", _modelWith(members));
    var errors = compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
    return errors.Count == 0
      ? compilation
      : throw new InvalidOperationException("The fixture does not compile: " + string.Join("; ", errors));
  }

  [Test]
  public async Task ANestedObjectRenamedByAttribute_IsFoundAsync() {
    await Assert.That(_found("""  [JsonPropertyName("adr")] public Address Address { get; set; } = new();"""))
      .IsEqualTo("Address=adr");
  }

  [Test]
  public async Task ACollectionRenamedByAttribute_AndAnObjectRenamedInsideItsElement_AreFoundAsync() {
    await Assert.That(_found("""  [JsonPropertyName("lns")] public List<Line> Lines { get; set; } = [];"""))
      .IsEqualTo("Lines=lns | Lines.Package=pkg")
      .Because("the walk reaches into a collection's element, where Line renames its Package");
  }

  [Test]
  public async Task AScalarRenamedByAttribute_IsNotFound_BecauseEntityFrameworkHonorsItAsync() {
    await Assert.That(_found("""
        [JsonPropertyName("nt")] public string Note { get; set; } = "";
        [JsonPropertyName("n")] public int? Count { get; set; }
        [JsonPropertyName("tg")] public List<string> Tags { get; set; } = [];
        [JsonPropertyName("d")] public Dictionary<string, Address> ByName { get; set; } = [];
        [JsonPropertyName("oid")] public OrderId Order { get; set; }
        [JsonPropertyName("m")] public Money Price { get; set; } = new();
        [JsonPropertyName("at")] public DateTimeOffset At { get; set; }
      """)).IsEqualTo(string.Empty)
      .Because("a primitive, a primitive collection, a dictionary, a strongly-typed id and a type with its own converter "
        + "are scalar properties to Entity Framework, which reads [JsonPropertyName] on a scalar");
  }

  [Test]
  public async Task AnAttributeNamingTheMemberItself_AndAMemberNeitherWriterSees_AreNotFoundAsync() {
    await Assert.That(_found("""
        [JsonPropertyName("Address")] public Address Address { get; set; } = new();
        [NotMapped][JsonPropertyName("x")] public Address Hidden { get; set; } = new();
        [JsonIgnore][JsonPropertyName("y")] public Address Skipped { get; set; } = new();
        public Address Plain { get; set; } = new();
      """)).IsEqualTo(string.Empty);
  }

  [Test]
  public async Task ATypeReachedTwice_IsWalkedOnce_AndASelfReferenceEndsAsync() {
    var compilation = _compile("""
        public Line First { get; set; } = new();
        public Line Second { get; set; } = new();
        public Model? Parent { get; set; }
      """);
    var model = compilation.GetTypeByMetadataName("TestApp.Model");

    var found = global::Whizbang.Generators.Shared.Models.RenamedComplexMemberDiscovery.From(model);

    await Assert.That(found.Select(m => m.Path).ToList()).IsEquivalentTo(["First.Package"])
      .Because("Line's Package is one declaration, reported once at its first path");
  }

  [Test]
  public async Task NoModel_FindsNothingAsync() {
    await Assert.That(global::Whizbang.Generators.Shared.Models.RenamedComplexMemberDiscovery.From(null)).IsEmpty();
  }
}
