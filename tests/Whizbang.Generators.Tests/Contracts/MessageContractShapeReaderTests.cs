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
/// What counts as a change to a message, and what doesn't: scenario rows A1, A4 to A7 and A12 of message contract
/// locking. Each change is judged by the shape's hash, because that is what the build compares with the lock.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractShapeReader.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractShape.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractShapeReaderTests {
  private const string BASELINE = """
      public record Cart : IEvent {
        [StreamId] public required Guid CartId { get; init; }
        public required string Customer { get; init; }
        public decimal Total { get; init; }
        public Address? ShipTo { get; init; }
        public Status Status { get; init; }
      }
      public record Address { public string City { get; init; } = ""; }
      public enum Status { Open = 0, Paid = 1 }
      """;

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheShape_NamesEveryMemberAndEveryTypeItContainsAsync() {
    var shape = _read(BASELINE);

    await Assert.That(shape.Kind).IsEqualTo("event");
    await Assert.That(shape.Fields.ToArray()).IsEquivalentTo(new ContractField[] {
      new("CartId", "guid", Required: true, StreamId: true),
      new("Customer", "string", Required: true),
      new("ShipTo", "{TestApp.Address}", Nullable: true),
      new("Status", "{TestApp.Status}"),
      new("Total", "decimal"),
    });
    await Assert.That(shape.Types.Select(static t => $"{t.Kind} {t.Name}").ToArray())
      .IsEquivalentTo(["object TestApp.Address", "enum TestApp.Status"]);
    await Assert.That(shape.Types[0].Fields.ToArray())
      .IsEquivalentTo(new ContractField[] { new("City", "string", Default: "\"\"") });
    await Assert.That(shape.Types[1].Members.ToArray()).IsEquivalentTo(["Open=0", "Paid=1"]);
  }

  /// <summary>
  /// Once a class is deleted, its lock is all that is left to write it back from. What it did besides having a shape is noted
  /// with it, and isn't part of the shape: a tag can come and go without a new version.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task WhatATypeDoesBesidesItsShape_IsNoted_AndIsNoChangeAsync() {
    const string plain = """
        public record Cart : IEvent {
          [StreamId] public Guid CartId { get; init; }
          [JsonPropertyName("area")] public string Region { get; init; } = "";
        }
        """;
    const string noted = """
        [Superseding, SchemaVersion(1), PinnedId("6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10"), Obsolete("not ours")]
        [SignalTag(Tag = "carts", Properties = new[] { "CartId", "area" }), StreamEndOfLife, SequenceIntegrity(Whizbang.Core.Messaging.SequenceIntegrity.Bounded, Cart.HOLD)]
        public record Cart : IEvent {
          internal const int HOLD = 250;
          [StreamId] public Guid CartId { get; init; }
          [SupersedingKey, JsonPropertyName("area")] public string Region { get; init; } = "";
        }
        """;

    var shape = _read(noted);

    await Assert.That(shape.Hash).IsEqualTo(_read(plain).Hash);
    await Assert.That(MessageContractDifferences.Between(_read(plain), shape)).IsEmpty();
    await Assert.That(shape.Attributes!.ToArray()).Contains(static a => a.EndsWith(".Superseding", StringComparison.Ordinal))
      .And.Contains(static a => a.Contains(".SequenceIntegrity(", StringComparison.Ordinal) && a.EndsWith(".Bounded, 250)", StringComparison.Ordinal));
    await Assert.That(shape.Attributes!.ToArray()).Contains("Whizbang.Core.Attributes.SignalTag(Tag = \"carts\", Properties = new string[] { \"CartId\", \"area\" })");
    await Assert.That(shape.Attributes!.Length).IsEqualTo(4).Because("what the lock says otherwise, and what isn't Whizbang's, is left out");
    var region = shape.Fields.Single(static f => f.Name == "area");
    await Assert.That(region.Member).IsEqualTo("Region");
    await Assert.That(region.Attributes!.Single()).EndsWith(".SupersedingKey");
    await Assert.That(_read(plain).Attributes).IsNull();
    await Assert.That(shape.Fields.Single(static f => f.Name == "CartId")).IsEqualTo(new ContractField("CartId", "guid", StreamId: true));
  }

  /// <summary>A service's own tag is one of Whizbang's by what it derives from, and is written under the name it has.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task ATagAServiceDerivesFromWhizbangs_IsNotedUnderItsOwnName_AndAListItLeavesOutAsNullAsync() {
    var shape = _read("""
        [Carted(Tag = "carts", Properties = null)]
        public record Cart : IEvent { public Guid CartId { get; init; } }
        public sealed class Carted : MessageTagAttribute;
        """);

    await Assert.That(shape.Attributes!.ToArray()).IsEquivalentTo(["TestApp.Carted(Tag = \"carts\", Properties = null)"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  // A1: the message's own members.
  [Arguments("public decimal Total { get; init; }", "public decimal Total { get; init; } public string? Coupon { get; init; }", "a field added")]
  [Arguments("public decimal Total { get; init; }", "", "a field removed")]
  [Arguments("public decimal Total { get; init; }", "public decimal Sum { get; init; }", "a field renamed")]
  [Arguments("public decimal Total { get; init; }", "public double Total { get; init; }", "a field retyped")]
  // A4: a type it contains.
  [Arguments("""public string City { get; init; } = "";""", """public string City { get; init; } = ""; public string? Zip { get; init; }""", "a field added to a nested type")]
  [Arguments("public Address? ShipTo", "public List<Address>? ShipTo", "one became many")]
  // A5: everything else a reader depends on.
  [Arguments("public decimal Total", """[JsonPropertyName("total")] public decimal Total""", "the JSON name")]
  [Arguments("Paid = 1", "Paid = 2", "an enum member's value")]
  [Arguments("Paid = 1", "Settled = 1", "an enum member's name")]
  [Arguments("Paid = 1", "Paid = 1, Sent = 2", "an enum member added")]
  [Arguments("public required string Customer", "public string Customer", "no longer required")]
  [Arguments("public decimal Total", "public decimal? Total", "now nullable")]
  [Arguments("public required string Customer", "public required string? Customer", "a reference now nullable")]
  [Arguments("[StreamId] public required Guid CartId", "public required Guid CartId", "the stream id")]
  [Arguments("public required string Customer", """[Protected("personal")] public required string Customer""", "now protected")]
  [Arguments("""City { get; init; } = "";""", """City { get; init; } = "Unknown";""", "a default value")]
  [Arguments("public decimal Total", "[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public decimal Total", "when it is left out")]
  [Arguments("public enum Status", "[JsonConverter(typeof(JsonStringEnumConverter<Status>))] public enum Status", "an enum's converter")]
  public async Task AChangeAReaderCanSee_ChangesTheHashAsync(string before, string after, string because) {
    await Assert.That(BASELINE).Contains(before);

    await Assert.That(_read(BASELINE.Replace(before, after)).Hash).IsNotEqualTo(_read(BASELINE).Hash).Because(because);
  }

  [Test]
  [RequiresAssemblyFiles]
  // A6: nothing a reader can see.
  [Arguments("public decimal Total { get; init; }\n", "", "public required string Customer", "public decimal Total { get; init; }\n  public required string Customer", "members reordered")]
  [Arguments("public decimal Total", "/* the sum */ public    decimal Total", "", "", "comments and spacing")]
  [Arguments("public decimal Total { get; init; }", "public decimal Total { get; init; } public bool IsFree => Total == 0; public void Clear() { }", "", "", "a computed member and a method")]
  [Arguments("public decimal Total { get; init; }", "public decimal Total { get; init; } [JsonIgnore] public string? Note { get; init; }", "", "", "a member JSON never sees")]
  [Arguments("public decimal Total { get; init; }", "public decimal Total { get; init; } = 0m;", "", "", "the type's own default, spelled out")]
  [Arguments("""City { get; init; } = "";""", "City { get; init; } = string.Empty;", "", "", "an empty string, spelled another way")]
  [Arguments("Open = 0, Paid = 1", "Open, Paid", "", "", "enum values, left implicit")]
  [Arguments("Address", "PostalAddress", "", "", "a nested type renamed")]
  [Arguments("public decimal Total { get; init; }", "public decimal Total { get; set; }", "", "", "a setter in place of an init")]
  public async Task AChangeNoReaderCanSee_KeepsTheHashAsync(string before, string after, string before2, string after2, string because) {
    await Assert.That(BASELINE).Contains(before);
    var changed = BASELINE.Replace(before, after);
    changed = before2.Length == 0 ? changed : changed.Replace(before2, after2);

    await Assert.That(_read(changed).Fields.Length).IsEqualTo(5);
    await Assert.That(_read(changed).Hash).IsEqualTo(_read(BASELINE).Hash).Because(because);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheMessagesOwnName_IsNotPartOfItsShapeAsync() {
    // D1: a renamed class keeps its key and history, so its shape can't change with it.
    await Assert.That(_read(BASELINE.Replace("record Cart ", "record Basket "), "Basket").Hash)
      .IsEqualTo(_read(BASELINE).Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnEventThatBecomesACommand_IsAChangeAsync() {
    await Assert.That(_read(BASELINE, kind: "command").Hash).IsNotEqualTo(_read(BASELINE).Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task MembersOfABaseType_AreTheMessagesOwnAsync() {
    // A4: a change in a base type is a change in every message under it.
    const string source = "public abstract record Base { public Guid Id { get; init; } }\npublic record Cart : Base, IEvent;";

    await Assert.That(_read(source).Fields.ToArray()).IsEquivalentTo(new ContractField[] { new("Id", "guid") });
    await Assert.That(_read(source.Replace("Guid Id", "string Id")).Hash).IsNotEqualTo(_read(source).Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ATypeFromAnotherAssembly_IsFollowedTooAsync() {
    var first = _readAcrossAssemblies("public record Money { public decimal Amount { get; init; } }");
    var second = _readAcrossAssemblies("public record Money { public decimal Amount { get; init; } public string? Currency { get; init; } }");

    await Assert.That(first.Types[0].Fields.ToArray()).IsEquivalentTo(new ContractField[] { new("Amount", "decimal") });
    await Assert.That(second.Hash).IsNotEqualTo(first.Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task PositionalRecords_ReadTheirParametersAsync() {
    var shape = _read("""public record Cart([property: StreamId] Guid Id, string Customer = "guest", int Count = 0) : IEvent;""");

    await Assert.That(shape.Fields.ToArray()).IsEquivalentTo(new ContractField[] {
      new("Count", "int"),
      new("Customer", "string", Default: "\"guest\""),
      new("Id", "guid", StreamId: true),
    });
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task CollectionsAndDictionaries_AreNamedByWhatTheyHoldAsync() {
    var shape = _read("""
        public record Cart : IEvent {
          public int[] Array { get; init; } = [];
          public byte[]? Bytes { get; init; }
          public Dictionary<string, List<Line?>>? Lines { get; init; }
          public IReadOnlyList<string?>? Names { get; init; }
          public HashSet<int?>? Set { get; init; }
        }
        public record Line { public int Count { get; init; } }
        """);

    await Assert.That(shape.Fields.Select(static f => $"{f.Name}: {f.Type}").ToArray()).IsEquivalentTo([
      "Array: list<int>",
      "Bytes: bytes",
      "Lines: map<string, list<{TestApp.Line}?>>",
      "Names: list<string?>",
      "Set: set<int?>",
    ]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ARecursiveType_IsDescribedOnceAsync() {
    // A12: finite, and stable whichever member is met first.
    var shape = _read("""
        public record Cart : IEvent { public Node? Root { get; init; } public Node? Other { get; init; } }
        public record Node { public int Value { get; init; } public Node? Left { get; init; } public List<Node>? Rest { get; init; } }
        """);

    await Assert.That(shape.Types.Length).IsEqualTo(1);
    await Assert.That(shape.Types[0].Fields.Select(static f => f.Type).ToArray())
      .IsEquivalentTo(["{TestApp.Node}", "list<{TestApp.Node}>", "int"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TwoTypesOfOneShape_AreStillTwoTypes_AndSwappingTheirMembersIsAChangeAsync() {
    const string source = """
        public record Cart : IEvent { public A? First { get; init; } public B? Second { get; init; } }
        public record A { public int X { get; init; } }
        public record B { public string? Y { get; init; } }
        """;

    await Assert.That(_read(source.Replace("A? First", "B? First").Replace("B? Second", "A? Second")).Hash)
      .IsNotEqualTo(_read(source).Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AGenericType_IsDescribedPerUseAsync() {
    var shape = _read("""
        public record Cart : IEvent { public Page<int>? Counts { get; init; } public Page<string>? Names { get; init; } }
        public record Page<T> { public List<T>? Items { get; init; } }
        """);

    await Assert.That(shape.Types.Select(static t => $"{t.Name}: {t.Fields[0].Type}").ToArray())
      .IsEquivalentTo(["TestApp.Page<int>: list<int>", "TestApp.Page<string>: list<string>"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ATypeWithItsOwnConverter_IsNamedByTheConverterAsync() {
    // The shape can't see what a converter writes, so the converter is what it records.
    var shape = _read("""
        public record Cart : IEvent { public Money? Total { get; init; } [JsonConverter(typeof(MoneyConverter))] public decimal Tax { get; init; } }
        [JsonConverter(typeof(MoneyConverter))] public record Money { public decimal Amount { get; init; } }
        public class MoneyConverter : JsonConverter<Money> {
          public override Money? Read(ref System.Text.Json.Utf8JsonReader r, Type t, System.Text.Json.JsonSerializerOptions o) => null;
          public override void Write(System.Text.Json.Utf8JsonWriter w, Money v, System.Text.Json.JsonSerializerOptions o) { }
        }
        """);

    await Assert.That(shape.Fields.Select(static f => f.Type).ToArray())
      .IsEquivalentTo(["converter<TestApp.MoneyConverter>", "{TestApp.Money}"]);
    await Assert.That(shape.Types[0].Kind).IsEqualTo("converter");
    await Assert.That(shape.Types[0].Converter).IsEqualTo("TestApp.MoneyConverter");
    await Assert.That(shape.Types[0].Fields.Length).IsEqualTo(0);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task StrongIds_AreIdsAsync() {
    var shape = _read("""
        public record Cart : IEvent { public CartId Id { get; init; } public MessageId Cause { get; init; } }
        [WhizbangId] public readonly partial struct CartId;
        """);

    await Assert.That(shape.Fields.Select(static f => f.Type).ToArray()).IsEquivalentTo(["id", "id"]);
    await Assert.That(shape.Types.Length).IsEqualTo(0);
  }

  private const string SHAPES = """
      public record Drawing : IEvent { public Shape? Main { get; init; } }
      [JsonPolymorphic, JsonDerivedType(typeof(Circle), "round"), JsonDerivedType(typeof(Square), "square")]
      public abstract record Shape { public string? Color { get; init; } }
      public record Circle : Shape { public int Radius { get; init; } }
      public record Square : Shape { public int Side { get; init; } }
      """;

  [Test]
  [RequiresAssemblyFiles]
  public async Task ABaseTypesVariants_AreRecordedUnderTheValueTheyAreStoredWithAsync() {
    // The generated JSON writes the simple name and ignores the attribute's own value, so the simple name is what counts.
    var shape = _read(SHAPES, "Drawing");

    var described = shape.Types.Single(static t => t.Name == "TestApp.Shape");
    await Assert.That(described.Variants!.Select(static v => $"{v.Value} {v.Type}").ToArray())
      .IsEquivalentTo(["Circle {TestApp.Circle}", "Square {TestApp.Square}"]);
    await Assert.That(shape.Types.Single(static t => t.Name == "TestApp.Circle").Fields.Select(static f => f.Name).ToArray())
      .IsEquivalentTo(["Color", "Radius"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASecondVariantOfTheSameSimpleName_ChangesTheValueOfTheFirst_AndTheHashAsync() {
    // Payloads stored as "Circle" can no longer be read once both are written by their full names.
    var both = _read(
      SHAPES.Replace("typeof(Square), \"square\"", "typeof(Other.Circle), \"other\"")
      + "\npublic static class Other { public record Circle : Shape { public int Radius { get; init; } } }", "Drawing");

    await Assert.That(both.Types.Single(static t => t.Name == "TestApp.Shape").Variants!.Select(static v => v.Value).ToArray())
      .IsEquivalentTo(["TestApp.Circle", "TestApp.Other.Circle"]);
    await Assert.That(both.Hash).IsNotEqualTo(_read(SHAPES, "Drawing").Hash);
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("Circle", "Disc", "a variant renamed: its stored value changes with it")]
  [Arguments(", JsonDerivedType(typeof(Square), \"square\")", "", "a variant removed")]
  [Arguments("int Side", "long Side", "a change inside a variant")]
  public async Task AChangeToAVariant_ChangesTheHashAsync(string before, string after, string because) {
    await Assert.That(SHAPES).Contains(before);

    await Assert.That(_read(SHAPES.Replace(before, after), "Drawing").Hash).IsNotEqualTo(_read(SHAPES, "Drawing").Hash).Because(because);
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("Shape", "Figure", "the base's own name is never written")]
  [Arguments("\"round\"", "\"circular\"", "the attribute's value is never written")]
  public async Task WhatIsNeverWritten_KeepsTheHashAsync(string before, string after, string because) {
    await Assert.That(SHAPES).Contains(before);

    await Assert.That(_read(SHAPES.Replace(before, after), "Drawing").Hash).IsEqualTo(_read(SHAPES, "Drawing").Hash).Because(because);
    await Assert.That(_read(SHAPES, "Drawing").Types.Length).IsEqualTo(3);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnInterfacesVariants_AreTheMessagesThatImplementItAsync() {
    // Only messages are registered for an interface, so a class that isn't one can't be stored there.
    const string source = """
        public record Order : IEvent { public IPayment? Payment { get; init; } }
        public interface IPayment { }
        public record Card : IEvent, IPayment { public string? Number { get; init; } }
        public record Cash : ICommand, IPayment { }
        public abstract record Draft : IEvent, IPayment { }
        internal record Hidden : IEvent, IPayment { }
        public record NotAMessage : IPayment { }
        """;
    var shape = _read(source, "Order");
    var added = _read(source + "\npublic static class Other { public record Card : IEvent, IPayment { public string? Number { get; init; } } }", "Order");

    await Assert.That(shape.Types.Single(static t => t.Name == "TestApp.IPayment").Variants!.Select(static v => v.Value).ToArray())
      .IsEquivalentTo(["Card", "Cash"]);
    await Assert.That(added.Types.Single(static t => t.Name == "TestApp.IPayment").Variants!.Select(static v => v.Value).ToArray())
      .IsEquivalentTo(["Cash", "TestApp.Card", "TestApp.Other.Card"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnyMessageAtAll_IsNamedAndNotOpenedAsync() {
    // A member that may hold any message holds messages with locks of their own, stored by full name.
    var shape = _read("""
        public record Batch : IEvent { public List<IMessage>? All { get; init; } public IEvent? One { get; init; } public ICommand? Next { get; init; } }
        """, "Batch");

    await Assert.That(shape.Fields.Select(static f => f.Type).ToArray())
      .IsEquivalentTo(["list<any message>", "any command", "any event"]);
    await Assert.That(shape.Types.Length).IsEqualTo(0);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedMember_RecordsItsClassAndPurposeAsync() {
    var shape = _read("""public record Cart : IEvent { [Protected("personal", "marketing")] public string? Email { get; init; } }""");

    await Assert.That(shape.Fields[0].Protected).IsEqualTo("personal/marketing");
  }

  [Test]
  [RequiresAssemblyFiles]
  [Arguments("int Count { get; init; } = 5;", "5")]
  [Arguments("int Count { get; init; } = FIVE;", "5")]
  [Arguments("int? Count { get; init; } = 0;", "0")]
  [Arguments("decimal Rate { get; init; } = 1.50m;", "1.5")]
  [Arguments("bool On { get; init; } = true;", "true")]
  [Arguments("bool? On { get; init; } = false;", "false")]
  [Arguments("char Mark { get; init; } = 'x';", "'x'")]
  [Arguments("DayOfWeek Day { get; init; } = DayOfWeek.Friday;", "5")]
  [Arguments("Version App { get; init; } = new /* none */ ();", "new ( )")]
  [Arguments("List<int> Items { get; init; } = [];", "[]")]
  [Arguments("List<int> Items { get; init; } = new();", "[]")]
  [Arguments("List<int> Items { get; init; } = new List<int>();", "[]")]
  [Arguments("List<int> Items { get; init; } = new List<int> { };", "[]")]
  [Arguments("IReadOnlyList<int> Items { get; init; } = Array.Empty<int>();", "[]")]
  [Arguments("IEnumerable<int> Items { get; init; } = System.Linq.Enumerable.Empty<int>();", "[]")]
  [Arguments("int[] Items { get; init; } = new int[0];", "[]")]
  [Arguments("int[] Items { get; init; } = new int[] { };", "[]")]
  [Arguments("System.Collections.Immutable.ImmutableArray<int> Items { get; init; } = System.Collections.Immutable.ImmutableArray<int>.Empty;", "[]")]
  [Arguments("Dictionary<string, int> Items { get; init; } = new(StringComparer.Ordinal);", "new ( StringComparer . Ordinal )")]
  [Arguments("List<int> Items { get; init; } = [1, 2];", "[ 1 , 2 ]")]
  [Arguments("int[] Items { get; init; } = new int[3];", "new int [ 3 ]")]
  [Arguments("int[] Items { get; init; } = new int[Size()]; private static int Size() => 0;", "new int [ Size ( ) ]")]
  [Arguments("List<int> Items { get; init; } = new List<int> { 1 };", "new List < int > { 1 }")]
  [Arguments("List<int> Items { get; init; } = new List<int>(4) { };", "new List < int > ( 4 ) { }")]
  [Arguments("System.Collections.ArrayList Items { get; init; } = new();", "[]")]
  [Arguments("int Count { get; init; } = 0;", null)]
  [Arguments("bool On { get; init; } = false;", null)]
  [Arguments("char Mark { get; init; } = '\\0';", null)]
  [Arguments("string Name { get; init; } = null!;", null)]
  [Arguments("string Name { get; init; } = default!;", null)]
  [Arguments("Guid Id { get; init; } = default(Guid);", null)]
  [Arguments("Guid Id { get; init; } = Guid.Empty;", null)]
  [Arguments("Guid? Id { get; init; } = Guid.Empty;", "Guid . Empty")]
  [Arguments("TimeSpan Wait { get; init; } = TimeSpan.Zero;", null)]
  public async Task ADefault_IsRecordedByItsValue_UnlessItIsTheTypesOwnAsync(string member, string? expected) {
    var shape = _read($"public record Cart : IEvent {{ public const int FIVE = 5; public {member} }}");

    await Assert.That(shape.Fields.Length).IsEqualTo(1);
    await Assert.That(shape.Fields[0].Default).IsEqualTo(expected);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ADefaultInAnotherAssembly_IsNotRecorded_EvenWhenItsSourceIsAtHandAsync() {
    // An editor hands over a project reference as source, and a command-line build as metadata. Both must lock alike.
    var shape = _readAcrossAssemblies("public record Money { public decimal Amount { get; init; } = 5m; }");

    await Assert.That(shape.Types[0].Fields[0].Default).IsNull();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task FrameworkTypes_AreNamedAndNotOpenedAsync() {
    var shape = _read("""
        public record Cart : IEvent {
          public Version? App { get; init; }
          public DateTimeOffset At { get; init; }
          public DateTime Local { get; init; }
          public System.Text.Json.JsonElement Raw { get; init; }
          public object? Whatever { get; init; }
        }
        """);

    await Assert.That(shape.Fields.Select(static f => f.Type).ToArray())
      .IsEquivalentTo(["System.Version", "datetimeoffset", "datetime", "json", "object"]);
    await Assert.That(shape.Types.Length).IsEqualTo(0);
  }

  /// <summary>A type parameter and <c>dynamic</c> are no class to open and no list: each is named as it is written.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task ATypeThatIsNeitherAClassNorAList_IsNamedAsItIsWrittenAsync() {
    var open = _read("public record Cart<T> : IEvent { public T? Item { get; init; } }", "Cart`1");
    var loose = _read("public record Cart : IEvent { public dynamic? Anything { get; init; } }");

    await Assert.That(open.Fields.ToArray()).IsEquivalentTo(new ContractField[] { new("Item", "T", Nullable: true) });
    await Assert.That(loose.Fields.ToArray()).IsEquivalentTo(new ContractField[] { new("Anything", "dynamic", Nullable: true) });
    await Assert.That(open.Types.Length + loose.Types.Length).IsEqualTo(0);
  }

  /// <summary>
  /// A member a version doesn't have must be readable without it. A positional member is, when its parameter has a default,
  /// and isn't when it has none: nothing else could give it a value.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("""string Coupon = "none" """, "WHIZ211")]
  [Arguments("string Coupon", "WHIZ226")]
  public async Task APositionalMemberMissingFromAVersion_IsReadableOnlyWithADefaultAsync(string parameter, string expected) {
    var locked = new MessageContractLock("TestApp.Cart", 1, "TestApp.Cart", null, ["Because"], _read("public record Cart : IEvent;")).ToJson();

    var found = (await AnalyzerTestHelper.GetDiagnosticsAsync<Whizbang.Generators.Analyzers.MessageContractAnalyzer>(
        _source($$"""public record Cart([InVersions(From = 2, Reason = "Coupons")] {{parameter}}) : IEvent;"""),
        [("/repo/.whizbang/contracts/TestApp.Cart/v1.json", locked)], new() { ["build_property.WhizbangLockContracts"] = "" }))
      .Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).ToArray();

    await Assert.That(found.Select(static d => d.Id).ToArray()).IsEquivalentTo([expected]);
    await Assert.That(found[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains(expected == "WHIZ226" ? "'Cart.Coupon'" : "version 2 of message 'TestApp.Cart'");
  }

  [RequiresAssemblyFiles]
  private static MessageContractShape _read(string types, string name = "Cart", string kind = "event") =>
    _shapeOf(GeneratorTestHelper.CreateCompilationWithFullReferences("TestAssembly", _source(types)), name, kind);

  [RequiresAssemblyFiles]
  private static MessageContractShape _readAcrossAssemblies(string moneyType) {
    var library = GeneratorTestHelper.CreateCompilationWithFullReferences("Money.Contracts", _source(moneyType));
    var app = GeneratorTestHelper.CreateCompilationWithFullReferences(
      "TestAssembly", _source("public record Cart : IEvent { public Money? Total { get; init; } }"));
    return _shapeOf(app.AddReferences(library.ToMetadataReference()), "Cart", "event");
  }

  private static MessageContractShape _shapeOf(Compilation compilation, string name, string kind) {
    var errors = compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException("The test's source does not compile: " + string.Join("; ", errors.Select(static e => e.ToString())));
    }
    return MessageContractShapeReader.Read(compilation.GetTypeByMetadataName("TestApp." + name)!, kind, compilation);
  }

  private static string _source(string types) => $$"""
      #nullable enable
      using System;
      using System.Collections.Generic;
      using System.Text.Json.Serialization;
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      using Whizbang.Core.ValueObjects;
      namespace TestApp;
      {{types}}
      """;
}
