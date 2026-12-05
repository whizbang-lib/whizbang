// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Whizbang.Core.Addressing;

/// <summary>
/// A destination's metadata with the addressed-delivery stamps laid over it (#2847), read through without copying
/// either: the publish path allocates this one small view instead of a merged dictionary. A stamp wins a key both
/// have, as a later metadata entry always has.
/// </summary>
/// <docs>messaging/addressed-delivery#cost-per-publish</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/StampedMetadataTests.cs</tests>
[SuppressMessage("Minor Code Smell", "S3267:Loops should be simplified with \"LINQ\" expressions", Justification = "Read on every publish: a LINQ filter allocates a closure and an iterator per read, the plain loop allocates nothing.")]
internal sealed class StampedMetadata(
    IReadOnlyDictionary<string, JsonElement> metadata, IReadOnlyDictionary<string, JsonElement> stamps)
  : IReadOnlyDictionary<string, JsonElement> {
  public JsonElement this[string key] =>
    TryGetValue(key, out var value) ? value : throw new KeyNotFoundException("No metadata entry named '" + key + "'.");

  public IEnumerable<string> Keys => this.Select(pair => pair.Key);

  public IEnumerable<JsonElement> Values => this.Select(pair => pair.Value);

  public int Count {
    get {
      var count = stamps.Count;
      foreach (var key in metadata.Keys) {
        if (!stamps.ContainsKey(key)) {
          count++;
        }
      }
      return count;
    }
  }

  public bool ContainsKey(string key) => stamps.ContainsKey(key) || metadata.ContainsKey(key);

  public bool TryGetValue(string key, [MaybeNullWhen(false)] out JsonElement value) =>
    stamps.TryGetValue(key, out value) || metadata.TryGetValue(key, out value);

  public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() {
    foreach (var pair in metadata) {
      if (!stamps.ContainsKey(pair.Key)) {
        yield return pair;
      }
    }
    foreach (var pair in stamps) {
      yield return pair;
    }
  }

  IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
