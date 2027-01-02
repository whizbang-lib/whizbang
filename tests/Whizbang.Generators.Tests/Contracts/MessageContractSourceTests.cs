// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Contracts;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// A class deleted after its event was locked comes back from the lock. Each test locks a type, writes it back, compiles
/// that alone, and reads its shape again: the hash has to be the locked one, or stored events would be read differently.
/// </summary>
/// <docs>tools/cli-contracts</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractSource.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractSourceTests {
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public record Cart : IEvent;", "no members")]
  [Arguments("public record Cart([property: StreamId] Guid CartId, string Customer, int Count = 3) : IEvent;", "a positional record")]
  [Arguments("""public record Cart : IEvent { public required string A { get; init; } public string? B { get; init; } public string C { get; init; } = ""; public string D { get; init; } = null!; public required string? E { get; init; } }""", "strings")]
  [Arguments("public record Cart : IEvent { public decimal A { get; init; } = 1.5m; public long B { get; init; } = 7; public double C { get; init; } = 0.25; public float D { get; init; } = 2.5f; public bool E { get; init; } = true; public char F { get; init; } = 'x'; public int? G { get; init; } = 0; public ulong H { get; init; } = 9; public byte I { get; init; } = 4; }", "defaults of numbers")]
  [Arguments("public record Cart : IEvent { public Guid A { get; init; } = Guid.NewGuid(); public DateTime B { get; init; } public DateTimeOffset? C { get; init; } public DateOnly D { get; init; } public TimeOnly E { get; init; } public TimeSpan F { get; init; } = TimeSpan.FromDays(1); public Uri? G { get; init; } public byte[]? H { get; init; } }", "times and the like")]
  [Arguments("public record Cart : IEvent { public List<string> A { get; init; } = []; public HashSet<int> B { get; init; } = new(); public Dictionary<string, decimal?> C { get; init; } = []; public required string?[] D { get; init; } public IReadOnlyDictionary<Guid, List<int>>? E { get; init; } }", "collections")]
  [Arguments("public record Cart : IEvent { public Status Status { get; init; } = Status.Paid; public Status? Before { get; init; } } public enum Status { Open = 0, Paid = 1 }", "an enum, and a member named like it")]
  [Arguments("public record Cart : IEvent { public Big Big { get; init; } } public enum Big : long { Small = -1, Huge = 9999999999 }", "an enum past int")]
  [Arguments("public record Cart : IEvent { public Big Big { get; init; } } public enum Big : ulong { Small = 1, Huge = 18446744073709551615 }", "an enum past long")]
  [Arguments("public record Cart : IEvent { public Address? Home { get; init; } public List<Address> Past { get; init; } = []; } public record Address { public required string City { get; init; } public Address? Next { get; init; } [FormerName(\"Zip\")] public string Post { get; init; } = \"\"; }", "a carried type that holds itself")]
  [Arguments("public record Cart : IEvent { public A.Money Price { get; init; } = null!; public B.Money? Tax { get; init; } } } namespace TestApp.A { public record Money { public decimal Amount { get; init; } } } namespace TestApp.B { public record Money { public long Cents { get; init; } }", "two carried types of one name")]
  [Arguments("public record Cart : IEvent { public Shape? Art { get; init; } } [JsonPolymorphic, JsonDerivedType(typeof(Circle)), JsonDerivedType(typeof(Square))] public abstract record Shape { public string Name { get; init; } = \"\"; } public record Circle : Shape { public int Radius { get; init; } } public record Square : Shape { public int Side { get; init; } }", "variants")]
  [Arguments("public record Cart : IEvent { [Protected(\"personal\")] public string? A { get; init; } [Protected(\"personal\", \"marketing\")] public required string B { get; init; } }", "protected members")]
  [Arguments("public record Cart : IEvent { [JsonPropertyName(\"a-b\")] public int First { get; init; } [JsonPropertyName(\"class\")] public int Second { get; init; } [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Third { get; init; } }", "JSON names and conditions")]
  [Arguments("public record Cart : IEvent { public JsonElement A { get; init; } public object? B { get; init; } public IEvent? C { get; init; } public IMessage? D { get; init; } }", "anything at all")]
  [Arguments("public class Cart : ICommand { public int A { get; set; } }", "a command")]
  public async Task AClassWrittenFromItsLock_LocksToTheSameShapeAsync(string types, string what) {
    var kind = types.Contains("ICommand", StringComparison.Ordinal) ? "command" : "event";
    var locked = _lock(types, kind);

    var written = MessageContractSource.Write(locked, isLatest: true);

    var back = _lock(written, kind, isWhole: true);
    await Assert.That(MessageContractDifferences.Between(locked.Shape, back.Shape)).IsEmpty().Because(what + "\n" + written);
    await Assert.That(back.Shape.Hash).IsEqualTo(locked.Shape.Hash).Because(what + "\n" + written);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task WhatTheClassDidBesides_ComesBackTooAsync() {
    var locked = _lock("""
        [Superseding, SignalTag(Tag = "carts", Properties = new[] { "CartId" })]
        public record Cart : IEvent {
          [StreamId] public Guid CartId { get; init; }
          [SupersedingKey, JsonPropertyName("area")] public string Region { get; init; } = "";
        }
        """, "event", version: 3, pin: "6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10", reasons: ["Regions \"replace\" stores"]);

    var written = MessageContractSource.Write(locked, isLatest: true);
    var back = _lock(written, "event", isWhole: true);

    await Assert.That(back.Shape).IsEqualTo(locked.Shape).Because(written);
    await Assert.That(written).Contains("SchemaVersion(3, Reason = \"Regions \\\"replace\\\" stores\")").And.Contains("PinnedId(\"6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10\")").And.Contains("string Region {");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnEarlierVersion_GetsANameOfItsOwn_AndSaysWhoseVersionItIsAsync() {
    var written = MessageContractSource.Write(_lock("public record Cart : IEvent { public int Total { get; init; } }", "event", version: 2, pin: "6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10", message: "carts.cart"), isLatest: false);

    await Assert.That(written).Contains("record CartV2 :").And.Contains("SchemaVersion(\"carts.cart\", 2").And.DoesNotContain("PinnedId");
    await Assert.That(MessageContractSource.Write(_lock("public record Cart : IEvent;", "event"), isLatest: false)).Contains("SchemaVersion(\"TestApp.Cart\", 1");
  }

  /// <summary>Only the converter knows what it writes, so the type it writes is named as it was, and the file says to check it.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AMemberWithAConverter_IsPointedOutAsync() {
    var shape = new MessageContractShape("event", [new("Price", "{Shop.Money}"), new("Code", "converter<Shop.CodeConverter>")], [new("Shop.Money", "converter", [], [], "Shop.MoneyConverter")]);

    var written = MessageContractSource.Write(new MessageContractLock("Shop.Cart", 1, "Shop.Cart", null, [], shape), isLatest: true);

    await Assert.That(written).Contains("global::Shop.Money Price").And.Contains("// Check:").And.Contains("Shop.CodeConverter").And.Contains("Shop.MoneyConverter");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task EachKindOfMessage_ComesBackAsThatKindAsync() {
    await Assert.That(MessageContractSource.Write(_lock("public record Cart : IMessage { public int A { get; init; } }", "message"), isLatest: true))
      .Contains("public sealed record Cart : global::Whizbang.Core.IMessage {");
    await Assert.That(MessageContractSource.Write(_lock("public record Cart : ICommand { public int A { get; init; } }", "command"), isLatest: true))
      .Contains("public sealed record Cart : global::Whizbang.Core.ICommand {");
    await Assert.That(MessageContractSource.Write(_lock("public record Cart : IEvent { public int A { get; init; } }", "event"), isLatest: true))
      .Contains("public sealed record Cart : global::Whizbang.Core.IEvent {");
  }

  /// <summary>A type with no namespace comes back with none, and a type inside another comes back inside a part of that one.</summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("public record Cart : IEvent { public Line? First { get; init; } } public record Line { public int Units { get; init; } }", "Cart", "namespace CartParts {")]
  [Arguments("namespace TestApp { public partial class Shop { public partial class Floor { public record Cart : IEvent { public Line? First { get; init; } } } } public record Line { public int Units { get; init; } } }", "TestApp.Shop+Floor+Cart", "namespace TestApp.CartParts {")]
  public async Task AClassIsWrittenBackWhereItWasAsync(string types, string type, string parts) {
    const string usings = "#nullable enable\nusing Whizbang.Core;\n";
    var locked = new MessageContractLock(type, 1, type, null, [], _shapeOf(usings + types, type));

    var written = MessageContractSource.Write(locked, isLatest: true);

    await Assert.That(_shapeOf(written, type).Hash).IsEqualTo(locked.Shape.Hash).Because(written);
    await Assert.That(written).Contains(parts);
    if (type == "Cart") {
      await Assert.That(written).Contains("// Written from its message contract lock.\n  /// <summary>").And.DoesNotContain("namespace Cart {").And.DoesNotContain("partial class");
    } else {
      await Assert.That(written).Contains("namespace TestApp {\n  public partial class Shop {\n  public partial class Floor {\n  /// <summary>");
      await Assert.That(written).Contains("public sealed record Cart : global::Whizbang.Core.IEvent {\n    public global::TestApp.CartParts.Line? First { get; init; }\n  }\n  }\n  }\n}\n");
    }
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AGenericCarriedType_IsWrittenOncePerUse_UnderItsOwnNameAsync() {
    var locked = _lock("public record Cart : IEvent { public Page<int>? Counts { get; init; } public Page<string>? Names { get; init; } } public record Page<T> { public List<T>? Items { get; init; } }", "event");

    var written = MessageContractSource.Write(locked, isLatest: true);

    await Assert.That(_lock(written, "event", isWhole: true).Shape.Hash).IsEqualTo(locked.Shape.Hash).Because(written);
    await Assert.That(written).Contains("public record Page {").And.Contains("public record Page2 {")
      .And.Contains("global::TestApp.CartParts.Page? Counts").And.Contains("global::TestApp.CartParts.Page2? Names");
  }

  /// <summary>Left without a value, a member that holds a reference would start as null without saying so. A number wouldn't.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AMemberThatHoldsAReference_AndHasNoDefault_SaysItStartsAsNullAsync() {
    var locked = _lock("""
        public record Cart : IEvent {
          public object A { get; init; } = null!;
          public Uri B { get; init; } = null!;
          public byte[] C { get; init; } = null!;
          public IMessage D { get; init; } = null!;
          public IEvent E { get; init; } = null!;
          public ICommand F { get; init; } = null!;
          public List<int> G { get; init; } = null!;
          public Line H { get; init; } = null!;
          public string I { get; init; } = null!;
          public int J { get; init; }
          public Status K { get; init; }
          public Guid L { get; init; }
        }
        public record Line { public int Units { get; init; } }
        public enum Status { Open = 0 }
        """, "event");

    var written = MessageContractSource.Write(locked, isLatest: true);

    await Assert.That(_lock(written, "event", isWhole: true).Shape.Hash).IsEqualTo(locked.Shape.Hash).Because(written);
    string[] lines = [
      "public object A { get; init; } = default!;",
      "public global::System.Uri B { get; init; } = default!;",
      "public byte[] C { get; init; } = default!;",
      "public global::Whizbang.Core.IMessage D { get; init; } = default!;",
      "public global::Whizbang.Core.IEvent E { get; init; } = default!;",
      "public global::Whizbang.Core.ICommand F { get; init; } = default!;",
      "public global::System.Collections.Generic.IReadOnlyList<int> G { get; init; } = default!;",
      "public global::TestApp.CartParts.Line H { get; init; } = default!;",
      "public string I { get; init; } = default!;",
      "public int J { get; init; }",
      "public global::TestApp.CartParts.Status K { get; init; }",
      "public global::System.Guid L { get; init; }",
    ];
    foreach (var line in lines) {
      await Assert.That(written).Contains($"    {line}\n");
    }
  }

  /// <summary>Only the types the lock knows to be references say so: a name that merely looks like one of them is left as it is.</summary>
  [Test]
  [Arguments("single")]
  [Arguments("octets")]
  [Arguments("float")]
  [Arguments("datestamp")]
  [Arguments("shopmoney.x")]
  [Arguments("shopcart.id")]
  [Arguments("Any message")]
  [Arguments("Any command")]
  [Arguments("strinx")]
  [Arguments("objecx")]
  public async Task AMemberOfATypeTheLockDoesNotKnowAsAReference_GetsNoDefaultAsync(string type) {
    var shape = new MessageContractShape("event", [new("A", type), new("B", "string")], []);

    var written = MessageContractSource.Write(new("TestApp.Cart", 1, "TestApp.Cart", null, [], shape), isLatest: true);

    await Assert.That(written).Contains($"    public {type} A {{ get; init; }}\n").And.Contains("    public string B { get; init; } = default!;\n");
  }

  /// <summary>A lock holds the names JSON has, and not all of them are names C# can use.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AMemberNameCSharpCannotUse_IsMadeIntoOne_AndStillWrittenUnderItsOwnAsync() {
    var shape = new MessageContractShape("event", [new("1st", "int"), new("a-b", "int"), new("class", "int"), new("snake_case", "int")], []);
    var locked = new MessageContractLock("TestApp.Cart", 2, "TestApp.Cart", null, ["The path is C:\\carts\there"], shape);

    var written = MessageContractSource.Write(locked, isLatest: true);

    await Assert.That(_lock(written, "event", isWhole: true).Shape.Hash).IsEqualTo(shape.Hash).Because(written);
    await Assert.That(written).Contains("[global::System.Text.Json.Serialization.JsonPropertyName(\"1st\")]\n    public int _1st { get; init; }")
      .And.Contains("[global::System.Text.Json.Serialization.JsonPropertyName(\"a-b\")]\n    public int a_b { get; init; }")
      .And.Contains("    public int @class { get; init; }").And.Contains("    public int snake_case { get; init; }")
      .And.DoesNotContain("JsonPropertyName(\"class\")").And.DoesNotContain("JsonPropertyName(\"snake_case\")");
    await Assert.That(written).Contains("SchemaVersion(2, Reason = \"The path is C:\\\\carts\\u0009here\")");
    await Assert.That(MessageContractSource.Write(new("TestApp.Cart", 1, "TestApp.Cart", null, [], new("event", [new("", "int")], [])), isLatest: true))
      .Contains("[global::System.Text.Json.Serialization.JsonPropertyName(\"\")]\n    public int _ { get; init; }");
  }

  [RequiresAssemblyFiles]
  private static MessageContractShape _shapeOf(string source, string type) {
    var compilation = GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", source);
    var errors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException("It does not compile: " + string.Join("; ", errors.Select(static e => e.ToString())) + "\n" + source);
    }
    return MessageContractShapeReader.Read(compilation.GetTypeByMetadataName(type)!, "event", compilation);
  }

  [RequiresAssemblyFiles]
  private static MessageContractLock _lock(
      string types, string kind, bool isWhole = false, int version = 1, string? pin = null, string[]? reasons = null, string message = "TestApp.Cart") {
    var compilation = GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", isWhole ? types : _source(types));
    var errors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException("It does not compile: " + string.Join("; ", errors.Select(static e => e.ToString())) + "\n" + types);
    }
    return new(message, version, "TestApp.Cart", pin, [.. reasons ?? []], MessageContractShapeReader.Read(compilation.GetTypeByMetadataName("TestApp.Cart")!, kind, compilation));
  }

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using System.Collections.Generic;
      using System.Text.Json;
      using System.Text.Json.Serialization;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace TestApp {
      {{types}}
      }
      """;
}
