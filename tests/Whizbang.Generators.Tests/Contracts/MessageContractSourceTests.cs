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
