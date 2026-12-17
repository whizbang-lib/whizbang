// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tags;

/// <summary>
/// Writes a tag payload: one JSON object holding the properties a tag extracts from its message,
/// with the tag's <c>ExtraJson</c> merged in. Generated <see cref="MessageTagRegistration.PayloadBuilder"/>s
/// call it, one <see cref="Write"/> per extracted property.
/// </summary>
/// <remarks>
/// <para>
/// The payload's bytes are what hooks forward (<c>Payload.GetRawText()</c>), so they are written exactly as
/// the property bag the builders used to serialize: keys are the C# property names in declaration order,
/// nulls are written, enums are numbers, and an <c>ExtraJson</c> key replaces a property of the same name
/// where that property stood, while its other keys follow the properties.
/// </para>
/// <para>
/// Each value is written by its runtime type, as the bag's <c>object</c> values were. Primitives go straight
/// to the writer; anything else is serialized through the <see cref="JsonTypeInfo"/> the registered contexts
/// generate for it. When no context describes the runtime type, the property's declared type is used: a
/// collection expression or a LINQ query assigned to an <c>IReadOnlyList&lt;T&gt;</c> or <c>IEnumerable&lt;T&gt;</c>
/// member holds a type only the compiler or the runtime names, and the message's context describes the member's
/// declared type. Nothing is discovered by reflection, so the payload builds under native AOT, where the
/// bag's <c>JsonSerializer.SerializeToElement</c> had no type metadata to use (#3101).
/// </para>
/// <para>
/// A strong id is written as its UUID string, by the converter its context uses on the transport. The bag wrote it
/// by reflection as its public members (<c>{"Value": ...}</c>), the one value whose bytes changed.
/// </para>
/// <para>
/// A protected member is written as its value wherever it sits, in a nested object too, never sealed: the payload is
/// what the hooks send on to callers (<see cref="Whizbang.Core.DataProtection.ProtectedClientOutput"/>).
/// </para>
/// </remarks>
/// <docs>fundamentals/messages/message-tags#payload</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/TagPayloadWriterTests.cs</tests>
public sealed class TagPayloadWriter : IDisposable {
  private readonly ArrayBufferWriter<byte> _buffer = new();
  private readonly Utf8JsonWriter _writer;
  private readonly HashSet<string> _written = new(StringComparer.Ordinal);
  private readonly JsonDocument? _extra;
  private readonly Dictionary<string, JsonElement>? _extraValues;
  private readonly List<string>? _extraOrder;
  private bool _completed;

  /// <summary>
  /// Starts a payload.
  /// </summary>
  /// <param name="extraJson">The tag's <c>ExtraJson</c>: a JSON object whose keys are merged into the payload, or <see langword="null"/>.</param>
  public TagPayloadWriter(string? extraJson = null) {
    _writer = new Utf8JsonWriter(_buffer);
    _writer.WriteStartObject();
    if (string.IsNullOrEmpty(extraJson)) {
      return;
    }

    _extra = JsonDocument.Parse(extraJson);
    _extraValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    _extraOrder = [];
    foreach (var property in _extra.RootElement.EnumerateObject()) {
      // A key repeated in ExtraJson keeps its first position and its last value, as the bag's indexer did.
      if (!_extraValues.ContainsKey(property.Name)) {
        _extraOrder.Add(property.Name);
      }
      _extraValues[property.Name] = property.Value;
    }
  }

  /// <summary>
  /// Writes one extracted property.
  /// </summary>
  /// <typeparam name="T">The property's declared type, used when no context describes the value's runtime type.</typeparam>
  /// <param name="name">The property's C# name, which is the payload key.</param>
  /// <param name="value">The property's value, written by its runtime type.</param>
  /// <exception cref="InvalidOperationException">No registered context describes the value's runtime or declared type.</exception>
  public void Write<T>(string name, T value) {
    ArgumentNullException.ThrowIfNull(name);
    // A name listed twice is one key, as it was in the bag.
    if (!_written.Add(name)) {
      return;
    }

    _writer.WritePropertyName(name);
    if (_extraValues is not null && _extraValues.TryGetValue(name, out var extraValue)) {
      extraValue.WriteTo(_writer);
      return;
    }

    WriteValue(_writer, value);
  }

  /// <summary>
  /// Finishes the payload, appending the <c>ExtraJson</c> keys no property claimed, and returns it.
  /// </summary>
  /// <returns>The payload, which owns its memory and stays valid after this writer is disposed.</returns>
  public JsonElement ToElement() {
    ObjectDisposedException.ThrowIf(_completed, this);
    _completed = true;
    if (_extraOrder is not null) {
      foreach (var name in _extraOrder.Where(_written.Add)) {
        _writer.WritePropertyName(name);
        _extraValues![name].WriteTo(_writer);
      }
    }

    _writer.WriteEndObject();
    _writer.Flush();
    return JsonElement.Parse(_buffer.WrittenSpan);
  }

  /// <inheritdoc />
  public void Dispose() {
    _writer.Dispose();
    _extra?.Dispose();
  }

  /// <summary>
  /// Writes <paramref name="value"/> as the serializer's defaults write a value of its runtime type.
  /// </summary>
  /// <typeparam name="T">The value's declared type, used when no context describes its runtime type.</typeparam>
  /// <param name="writer">The writer, positioned where a value goes.</param>
  /// <param name="value">The value.</param>
  /// <exception cref="InvalidOperationException">No registered context describes the value's runtime or declared type.</exception>
  public static void WriteValue<T>(Utf8JsonWriter writer, T value) {
    ArgumentNullException.ThrowIfNull(writer);
    if (!_tryWritePrimitive(writer, value)) {
      _writeThroughContexts(writer, value!, typeof(T));
    }
  }

  // The types the serializer writes with a single writer call; each call here is the one its converter makes.
  private static bool _tryWritePrimitive(Utf8JsonWriter writer, object? value) {
    switch (value) {
      case null: writer.WriteNullValue(); return true;
      case string s: writer.WriteStringValue(s); return true;
      case Guid g: writer.WriteStringValue(g); return true;
      case bool b: writer.WriteBooleanValue(b); return true;
      case int i: writer.WriteNumberValue(i); return true;
      case long l: writer.WriteNumberValue(l); return true;
      case short sh: writer.WriteNumberValue(sh); return true;
      case byte by: writer.WriteNumberValue(by); return true;
      case uint ui: writer.WriteNumberValue(ui); return true;
      case ulong ul: writer.WriteNumberValue(ul); return true;
      case ushort us: writer.WriteNumberValue(us); return true;
      case sbyte sb: writer.WriteNumberValue(sb); return true;
      case double d: writer.WriteNumberValue(d); return true;
      case float f: writer.WriteNumberValue(f); return true;
      case decimal m: writer.WriteNumberValue(m); return true;
      case char c: writer.WriteStringValue([c]); return true;
      case DateTime dt: writer.WriteStringValue(dt); return true;
      case DateTimeOffset dto: writer.WriteStringValue(dto); return true;
      case Uri uri: writer.WriteStringValue(uri.OriginalString); return true;
      case JsonElement element: element.WriteTo(writer); return true;
      default: return false;
    }
  }

  private static void _writeThroughContexts(Utf8JsonWriter writer, object value, Type declaredType) {
    var type = value.GetType();
    if (_options.TryGetTypeInfo(type, out var typeInfo)) {
      JsonSerializer.Serialize(writer, value, typeInfo);
      return;
    }

    // A runtime type no context can describe (the compiler's type for a collection expression, a LINQ iterator)
    // is written as its declared type, which the message's context describes.
    if (declaredType != typeof(object) && _options.TryGetTypeInfo(declaredType, out var declaredInfo)) {
      JsonSerializer.Serialize(writer, value, declaredInfo);
      return;
    }

    // An enum no context describes has no converter of its own, so it is its number, as the serializer writes it.
    if (value is Enum e) {
      _writeEnumNumber(writer, e);
      return;
    }

    throw new InvalidOperationException(
      $"No JSON type info found for {TypeNameFormatter.DisplayName(type)} in a tag payload. " +
      "Ensure the type is registered in a JsonSerializerContext, or leave the property out of the tag's Properties.");
  }

  private static void _writeEnumNumber(Utf8JsonWriter writer, Enum value) {
    switch (value.GetTypeCode()) {
      case TypeCode.UInt64: writer.WriteNumberValue(Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture)); break;
      case TypeCode.UInt32: writer.WriteNumberValue(Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture)); break;
      default: writer.WriteNumberValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)); break;
    }
  }

  // The registered contexts on the serializer's defaults: nulls written, no naming policy, no converters beyond what
  // each context describes. Not CreateCombinedOptions() as it is, whose WhenWritingNull would drop nested nulls the
  // payload has always carried. A tag payload goes to the hooks that send it on to callers, so a protected member of
  // a nested object is written as its value, as a protected property the tag extracts is (ProtectedClientOutput).
  // Rebuilt when a context registers after it was built.
  private static JsonSerializerOptions _options {
    get {
      var generation = JsonContextRegistry.Generation;
      var cached = Volatile.Read(ref _cachedOptions);
      if (cached is not null && cached.Generation == generation) {
        return cached.Options;
      }

      var options = new JsonSerializerOptions {
        TypeInfoResolver = JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver,
      }.ForClients();
      options.MakeReadOnly();
      Volatile.Write(ref _cachedOptions, new CachedOptions(generation, options));
      return options;
    }
  }

  private static CachedOptions? _cachedOptions;

  private sealed record CachedOptions(long Generation, JsonSerializerOptions Options);
}
