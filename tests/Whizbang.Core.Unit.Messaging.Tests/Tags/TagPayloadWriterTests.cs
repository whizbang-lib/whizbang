// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Tags;

namespace Whizbang.Core.Tests.Tags;

/// <summary>
/// A tag payload is written without reflection, and its bytes are the bytes the generated builders wrote before,
/// when they serialized an object bag with <c>JsonSerializer.SerializeToElement</c> (#3101).
/// </summary>
/// <remarks>
/// <para>
/// Hooks forward the payload's raw text (to browsers, among others), so each case compares the new payload with
/// the bag's output: the bag is still built here, by reflection, as the reference.
/// </para>
/// <para>
/// The payload's own keys and every value are the bag's. Inside a nested object the keys come in the order the
/// registered contexts write that type everywhere else, on the transport included (each type's own properties in
/// reverse source order), where reflection used source order: same keys, same values, so a parsed payload is the
/// same. Matching reflection's order would need reflection, which is what native AOT does not have.
/// </para>
/// <para>
/// A strong id is the one value that changes on purpose: the bag wrote its public members (<c>{"Value": ...}</c>),
/// and the payload writes the UUID string its converter writes everywhere else, top level or nested.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Tags/TagPayloadWriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageTagDiscoveryGenerator.cs</code-under-test>
[Category("Core")]
[Category("Tags")]
// Reads what this assembly's generated registries hold, which the tests under this key clear and put back.
[NotInParallel("TagRegistry")]
public class TagPayloadWriterTests {
  private static readonly DateTimeOffset _at = new(2026, 12, 13, 21, 30, 15, 123, TimeSpan.FromHours(-5));

  private static TagPayloadShapesEvent _shapes(bool withNulls) => new() {
    Id = Guid.Parse("0193c6a1-7d2e-7b4f-9a10-2f3e4d5c6b7a"),
    MaybeId = withNulls ? null : Guid.Parse("0193c6a1-7d2e-7b4f-9a10-000000000001"),
    Name = "Ünïcode <&> \"quoted\"",
    Note = withNulls ? null : "note",
    Count = 42,
    Total = 9_007_199_254_740_993L,
    Amount = 1234.5600m,
    Ratio = 0.1 + 0.2,
    Active = true,
    When = _at.UtcDateTime,
    At = _at,
    Shade = TagPayloadShade.Deep,
    MaybeShade = withNulls ? null : TagPayloadShade.Pale,
    Address = withNulls ? null : new TagPayloadAddress { Street = "1 Main", City = null, Zip = 12345, OwnerId = TagPayloadOrderId.From(Guid.Parse("0193c6a1-7d2e-7b4f-9a10-0000000000cc")) },
    Tags = withNulls ? null : ["a", "b"],
    Addresses = [new TagPayloadAddress { Street = null, City = "Springfield", Zip = null }],
    Counts = new Dictionary<string, int> { ["x"] = 1, ["y"] = 2 },
    Body = JsonElement.Parse("""{"nested":[1,2,{"k":null}]}"""),
    Letter = 'q',
    OrderId = TagPayloadOrderId.From(Guid.Parse("0193c6a1-7d2e-7b4f-9a10-0000000000aa")),
    MaybeOrderId = withNulls ? null : TagPayloadOrderId.From(Guid.Parse("0193c6a1-7d2e-7b4f-9a10-0000000000bb")),
  };

  private static JsonElement _payload(object message, string tag) =>
    MessageTagRegistry.GetTagsFor(message.GetType()).Single(t => t.Tag == tag).PayloadBuilder(message);

  // What the generated builders wrote before #3101: the properties, in declaration order, in an object bag. One
  // deliberate difference: a strong id is its UUID string, as its registered converter writes it on the transport,
  // where reflection wrote its public members ({"Value": ...}).
  private static readonly JsonSerializerOptions _bagOptions = new() { Converters = { new TagPayloadOrderIdJsonConverter() } };

  private static string _bagJson(TagPayloadShapesEvent e) =>
    JsonSerializer.SerializeToElement(new Dictionary<string, object?> {
      ["Id"] = e.Id,
      ["MaybeId"] = e.MaybeId,
      ["Name"] = e.Name,
      ["Note"] = e.Note,
      ["Count"] = e.Count,
      ["Total"] = e.Total,
      ["Amount"] = e.Amount,
      ["Ratio"] = e.Ratio,
      ["Active"] = e.Active,
      ["When"] = e.When,
      ["At"] = e.At,
      ["Shade"] = e.Shade,
      ["MaybeShade"] = e.MaybeShade,
      ["Address"] = e.Address,
      ["Tags"] = e.Tags,
      ["Addresses"] = e.Addresses,
      ["Counts"] = e.Counts,
      ["Body"] = e.Body,
      ["Letter"] = e.Letter,
      ["OrderId"] = e.OrderId,
      ["MaybeOrderId"] = e.MaybeOrderId,
    }, _bagOptions).GetRawText();

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task PayloadBuilder_EveryValueShape_WritesTheBytesTheObjectBagWroteAsync(bool withNulls) {
    var message = _shapes(withNulls);

    var payload = _payload(message, "tag-payload-shapes");
    using var bag = JsonDocument.Parse(_bagJson(message));

    await Assert.That(_keys(payload)).IsEquivalentTo(_keys(bag.RootElement), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    foreach (var property in bag.RootElement.EnumerateObject()) {
      var written = payload.GetProperty(property.Name);
      // A value with no nested object is the bag's byte for byte; one with a nested object has the same keys
      // and values (see the remarks).
      if (_holdsAnObject(property.Value)) {
        await Assert.That(JsonElement.DeepEquals(written, property.Value)).IsTrue()
          .Because($"{property.Name}: {written.GetRawText()} vs {property.Value.GetRawText()}");
      } else {
        await Assert.That(written.GetRawText()).IsEqualTo(property.Value.GetRawText());
      }
    }
  }

  private static string[] _keys(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name)];

  private static bool _holdsAnObject(JsonElement element) => element.ValueKind switch {
    JsonValueKind.Object => true,
    JsonValueKind.Array => element.EnumerateArray().Any(_holdsAnObject),
    _ => false,
  };

  [Test]
  public async Task PayloadBuilder_StrongId_WritesTheUuidStringTheTransportWritesAsync() {
    var message = _shapes(withNulls: false);

    var payload = _payload(message, "tag-payload-shapes");

    // The bag wrote {"Value":"..."} here: reflection over the id's public members, not its converter.
    await Assert.That(payload.GetProperty("OrderId").GetRawText()).IsEqualTo("\"0193c6a1-7d2e-7b4f-9a10-0000000000aa\"");
    await Assert.That(payload.GetProperty("MaybeOrderId").GetRawText()).IsEqualTo("\"0193c6a1-7d2e-7b4f-9a10-0000000000bb\"");
    await Assert.That(payload.GetProperty("Address").GetProperty("OwnerId").GetRawText())
      .IsEqualTo("\"0193c6a1-7d2e-7b4f-9a10-0000000000cc\"");
  }

  /// <summary>
  /// A member declared as a collection interface holds a type no context describes: the compiler's own type for
  /// a collection expression, or a LINQ iterator. The bag wrote both as arrays, and so does the payload, through
  /// the declared type's info. A <see cref="Uri"/> is its original string, as the serializer writes it.
  /// </summary>
  [Test]
  public async Task PayloadBuilder_DeclaredCollectionInterfaceAndUri_WritesTheBytesTheObjectBagWroteAsync() {
    var source = new List<int> { 1, 2, 3 };
    var message = new TagPayloadDeclaredTypesEvent {
      Id = Guid.Parse("0193c6a1-7d2e-7b4f-9a10-000000000003"),
      Names = ["a", "b"],
      Evens = source.Where(i => i % 2 == 1).Select(i => i * 10),
      Link = new Uri("https://example.com/a?b=c d"),
    };
    var bag = new Dictionary<string, object?> {
      ["Id"] = message.Id,
      ["Names"] = message.Names,
      ["Evens"] = message.Evens,
      ["Link"] = message.Link,
    };

    var payload = _payload(message, "tag-payload-declared-types");

    await Assert.That(payload.GetRawText()).IsEqualTo(JsonSerializer.SerializeToElement(bag).GetRawText());
  }

  [Test]
  public async Task PayloadBuilder_ExtraJson_ReplacesInPlaceAndAppendsTheRestAsTheBagDidAsync() {
    var message = new TagPayloadExtraEvent { Name = "n", Count = 1, Skipped = "s" };
    // The bag: properties first, then each extra key assigned over them; a repeated extra key keeps its first
    // position and its last value.
    var bag = new Dictionary<string, object?> { ["Name"] = message.Name, ["Count"] = message.Count };
    using (var extra = JsonDocument.Parse("""{"Count": 99, "source": "api", "source": "web"}""")) {
      foreach (var property in extra.RootElement.EnumerateObject()) {
        bag[property.Name] = property.Value.Clone();
      }
    }

    var payload = _payload(message, "tag-payload-extra");

    await Assert.That(payload.GetRawText()).IsEqualTo(JsonSerializer.SerializeToElement(bag).GetRawText());
    await Assert.That(payload.GetRawText()).IsEqualTo("""{"Name":"n","Count":99,"source":"web"}""");
  }

  /// <summary>
  /// Every primitive the writer handles itself, and an enum over each underlying-type branch that no message
  /// carries (so no context describes it), boxed as a bag value is.
  /// </summary>
  [Test]
  [Arguments((short)-3)]
  [Arguments((byte)250)]
  [Arguments(4_000_000_000u)]
  [Arguments(ulong.MaxValue)]
  [Arguments((ushort)65_000)]
  [Arguments((sbyte)-100)]
  [Arguments(1.5f)]
  [Arguments('é')]
  [Arguments(TagPayloadUnregisteredLong.Far)]
  [Arguments(TagPayloadUnregisteredULong.Max)]
  [Arguments(TagPayloadUnregisteredUInt.Max)]
  public async Task WriteValue_PrimitiveOrUnregisteredEnum_WritesWhatTheSerializerWritesAsync(object value) {
    var written = _writeValue(value);

    await Assert.That(written).IsEqualTo(JsonSerializer.Serialize<object>(value));
  }

  [Test]
  public async Task WriteValue_Uri_WritesWhatTheSerializerWritesAsync() {
    var value = new Uri("/relative/path?q=1", UriKind.Relative);

    await Assert.That(_writeValue(value)).IsEqualTo(JsonSerializer.Serialize<object>(value));
  }

  [Test]
  public async Task WriteValue_TypeNoContextDescribes_ThrowsNamingTheTypeAsync() {
    var thrown = await Assert.That(() => _writeValue(new TagPayloadUnregisteredShape()))
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(nameof(TagPayloadUnregisteredShape));
  }

  [Test]
  public async Task WriteValue_DeclaredTypeNoContextDescribesEither_ThrowsNamingTheTypeAsync() {
    var thrown = await Assert.That(() => {
      var buffer = new System.Buffers.ArrayBufferWriter<byte>();
      using var writer = new Utf8JsonWriter(buffer);
      TagPayloadWriter.WriteValue(writer, new TagPayloadUnregisteredShape());
    }).Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(nameof(TagPayloadUnregisteredShape));
  }

  [Test]
  public async Task Write_SameNameTwice_WritesOneKeyAsTheBagDidAsync() {
    using var writer = new TagPayloadWriter();
    writer.Write("A", 1);
    writer.Write("A", 1);

    await Assert.That(writer.ToElement().GetRawText()).IsEqualTo("""{"A":1}""");
  }

  [Test]
  public async Task ToElement_SecondCall_ThrowsObjectDisposedAsync() {
    using var writer = new TagPayloadWriter();
    writer.ToElement();

    await Assert.That(() => writer.ToElement()).Throws<ObjectDisposedException>();
  }

  [Test]
  public async Task ToElement_Payload_StaysValidAfterTheWriterIsDisposedAsync() {
    JsonElement payload;
    using (var writer = new TagPayloadWriter("""{"source":"api"}""")) {
      writer.Write("Id", 7);
      payload = writer.ToElement();
    }

    await Assert.That(payload.GetProperty("source").GetString()).IsEqualTo("api");
  }

  [Test]
  public async Task Write_NullName_ThrowsAsync() {
    using var writer = new TagPayloadWriter();

    await Assert.That(() => writer.Write(null!, 1)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task WriteValue_NullWriter_ThrowsAsync() {
    await Assert.That(() => TagPayloadWriter.WriteValue(null!, 1)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task WriteValue_SecondCall_ReusesTheOptionsBuiltForTheRegistryAsync() {
    // Two values of a registered type: the second is written with the options the first built, and the
    // bytes are the same.
    var first = _writeValue(new TagPayloadAddress { Street = "s", City = "c", Zip = 1 });
    var second = _writeValue(new TagPayloadAddress { Street = "s", City = "c", Zip = 1 });

    await Assert.That(second).IsEqualTo(first);
  }

  private static string _writeValue(object value) {
    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      TagPayloadWriter.WriteValue(writer, value);
    }
    return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
  }
}

/// <summary>An enum a tagged message carries, so its context describes it.</summary>
public enum TagPayloadShade {
  /// <summary>Pale.</summary>
  Pale = 1,
  /// <summary>Deep.</summary>
  Deep = 7,
}

/// <summary>A nested value a tagged message carries.</summary>
public sealed record TagPayloadAddress {
  /// <summary>The street.</summary>
  public string? Street { get; init; }
  /// <summary>The city.</summary>
  public string? City { get; init; }
  /// <summary>The postal code.</summary>
  public int? Zip { get; init; }
  /// <summary>A strong id nested in an object.</summary>
  public TagPayloadOrderId? OwnerId { get; init; }
}

/// <summary>A strong id a tagged message carries.</summary>
[WhizbangId]
[PinnedId("6a1d3c5e-2b4f-4c7a-9e8d-1f2a3b4c5d6e")]
public readonly partial struct TagPayloadOrderId;

/// <summary>A tagged message with one property of each value shape a payload carries.</summary>
[SignalTag(Tag = "tag-payload-shapes")]
public sealed record TagPayloadShapesEvent : IEvent {
  /// <summary>A Guid, the stream id.</summary>
  [StreamId]
  public Guid Id { get; init; }
  /// <summary>A nullable Guid.</summary>
  public Guid? MaybeId { get; init; }
  /// <summary>A string the encoder escapes.</summary>
  public string Name { get; init; } = "";
  /// <summary>A nullable string.</summary>
  public string? Note { get; init; }
  /// <summary>An int.</summary>
  public int Count { get; init; }
  /// <summary>A long past double precision.</summary>
  public long Total { get; init; }
  /// <summary>A decimal with trailing zeros.</summary>
  public decimal Amount { get; init; }
  /// <summary>A double that does not round-trip in short form.</summary>
  public double Ratio { get; init; }
  /// <summary>A bool.</summary>
  public bool Active { get; init; }
  /// <summary>A UTC DateTime.</summary>
  public DateTime When { get; init; }
  /// <summary>A DateTimeOffset with an offset.</summary>
  public DateTimeOffset At { get; init; }
  /// <summary>An enum.</summary>
  public TagPayloadShade Shade { get; init; }
  /// <summary>A nullable enum.</summary>
  public TagPayloadShade? MaybeShade { get; init; }
  /// <summary>A nested record with a null member.</summary>
  public TagPayloadAddress? Address { get; init; }
  /// <summary>A list of strings.</summary>
  public List<string>? Tags { get; init; }
  /// <summary>A list of nested records.</summary>
  public List<TagPayloadAddress> Addresses { get; init; } = [];
  /// <summary>A dictionary.</summary>
  public Dictionary<string, int> Counts { get; init; } = [];
  /// <summary>A raw JSON element.</summary>
  public JsonElement Body { get; init; }
  /// <summary>A char.</summary>
  public char Letter { get; init; }
  /// <summary>A strong id.</summary>
  public TagPayloadOrderId OrderId { get; init; }
  /// <summary>A nullable strong id.</summary>
  public TagPayloadOrderId? MaybeOrderId { get; init; }
}

/// <summary>A tagged message whose tag narrows its properties and merges extra JSON over them.</summary>
[SignalTag(Tag = "tag-payload-extra", Properties = ["Name", "Count"], ExtraJson = """{"Count": 99, "source": "api", "source": "web"}""")]
public sealed record TagPayloadExtraEvent : IEvent {
  /// <summary>The stream id, not extracted.</summary>
  [StreamId]
  public Guid Id { get; init; }
  /// <summary>Extracted.</summary>
  public string Name { get; init; } = "";
  /// <summary>Extracted, then replaced by the extra JSON.</summary>
  public int Count { get; init; }
  /// <summary>Not extracted.</summary>
  public string Skipped { get; init; } = "";
}

/// <summary>An enum over long that no message carries.</summary>
public enum TagPayloadUnregisteredLong : long {
  /// <summary>Past int.</summary>
  Far = 5_000_000_000L,
}

/// <summary>An enum over ulong that no message carries.</summary>
public enum TagPayloadUnregisteredULong : ulong {
  /// <summary>Past long.</summary>
  Max = ulong.MaxValue,
}

/// <summary>An enum over uint that no message carries.</summary>
public enum TagPayloadUnregisteredUInt : uint {
  /// <summary>Past int.</summary>
  Max = uint.MaxValue,
}

/// <summary>A tagged message whose members are declared as collection interfaces and a <see cref="Uri"/>.</summary>
[SignalTag(Tag = "tag-payload-declared-types")]
public sealed record TagPayloadDeclaredTypesEvent : IEvent {
  /// <summary>The stream id.</summary>
  [StreamId]
  public Guid Id { get; init; }
  /// <summary>A list interface, set from a collection expression.</summary>
  public IReadOnlyList<string> Names { get; init; } = [];
  /// <summary>A sequence interface, set from a LINQ query.</summary>
  public IEnumerable<int> Evens { get; init; } = [];
  /// <summary>A URI.</summary>
  public Uri? Link { get; init; }
}

/// <summary>A class no message carries, so no context describes it.</summary>
public sealed class TagPayloadUnregisteredShape {
  /// <summary>A value.</summary>
  public int Value { get; init; }
}
