// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Whizbang.Core.Observability;

/// <summary>
/// Which version of which message a payload was written as, carried beside the payload on the wire and in stored metadata
/// (<c>"cv"</c>). It describes the payload it is next to: a payload serialized here has this service's version, one kept as
/// its sender wrote it has the sender's.
/// </summary>
/// <remarks>
/// Without one, the version is unknown, not 1. A message at version 1 that is named after its type carries none, and so does
/// one stored by a service whose library was too old to know the member.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeContractWireTests.cs</tests>
public sealed record MessageContractStamp {
  /// <summary>The message's key, or null when that is the payload's type name.</summary>
  [JsonPropertyName("k")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Key { get; init; }

  /// <summary>The version.</summary>
  [JsonPropertyName("v")]
  public int Version { get; init; }

  /// <summary>
  /// For a composite whose children are written with it: each child's own stamp, by ordinal, with a null entry for one there
  /// is nothing to say of. Null when that is every child.
  /// </summary>
  [JsonPropertyName("i")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public List<MessageContractStamp?>? Inner { get; init; }

  /// <summary>The list a composite carries: null when nothing is said of any child.</summary>
  /// <param name="contracts">Each child's stamp, by ordinal.</param>
  internal static List<MessageContractStamp?>? ListOf(IEnumerable<MessageContractStamp?> contracts) {
    List<MessageContractStamp?> list = [.. contracts];
    return list.TrueForAll(static c => c is null) ? null : list;
  }

  /// <summary>
  /// The stamp in the text of stored metadata, or null as <see cref="In(JsonElement)"/>. Text that is no JSON has none: whoever
  /// reads the metadata for itself says so.
  /// </summary>
  /// <param name="metadataJson">The metadata's text, or null.</param>
  [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
  public static MessageContractStamp? InText(string? metadataJson) {
    // Looked for before it is parsed: hardly any event has one.
    if (metadataJson?.Contains("\"" + NAME + "\"", StringComparison.Ordinal) != true) {
      return null;
    }
    try {
      return In(JsonElement.Parse(metadataJson));
    } catch (JsonException) {
      return null;
    }
  }

  /// <summary>The member's name in stored metadata, as on the wire.</summary>
  public const string NAME = "cv";

  /// <summary>
  /// The stamp in stored metadata read as a dictionary, or null when it has none, or one that says nothing a version can be
  /// read from.
  /// </summary>
  /// <param name="metadata">The metadata's members.</param>
  public static MessageContractStamp? In(IReadOnlyDictionary<string, JsonElement> metadata) {
    ArgumentNullException.ThrowIfNull(metadata);
    return metadata.TryGetValue(NAME, out var stamp) ? _read(stamp) : null;
  }

  /// <summary>The stamp in a stored metadata document, or null as <see cref="In(IReadOnlyDictionary{string, JsonElement})"/>.</summary>
  /// <param name="metadata">The metadata document.</param>
  public static MessageContractStamp? In(JsonElement metadata) =>
    metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty(NAME, out var stamp) ? _read(stamp) : null;

  private static MessageContractStamp? _read(JsonElement stamp) {
    if (stamp.ValueKind != JsonValueKind.Object || !stamp.TryGetProperty("v", out var version)
        || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number < 1) {
      return null;
    }
    var hasKey = stamp.TryGetProperty("k", out var key) && key.ValueKind == JsonValueKind.String;
    return new() { Version = number, Key = hasKey ? key.GetString() : null };
  }
}
