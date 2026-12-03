// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Locks;

/// <summary>A grant as the cascade carries it (D4): the holding's token, its lock and its operation.</summary>
/// <param name="Token">The holding.</param>
/// <param name="LockName">The lock.</param>
/// <param name="OperationId">Its operation (null for a session).</param>
/// <docs>fundamentals/locks/named-locks#the-grant-travels-with-the-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed record CarriedGrant(long Token, string LockName, Guid? OperationId);

/// <summary>
/// How a grant rides the cascade (D4): a receptor's grants (the ones it acquired and the ones its message carried) are
/// stamped on the hop metadata of every message it causes, under <see cref="METADATA_KEY"/>, and read back on the far
/// side. An ending with no declared operation releases what its cascade carries, and the reaper treats live work that
/// carries a grant as that grant's renewal (D3). Nothing here is written to the database on its own.
/// </summary>
/// <docs>fundamentals/locks/named-locks#the-grant-travels-with-the-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public static class LockGrantCarrier {
  /// <summary>The hop metadata key; the SQL of migration 882 looks for it by this name.</summary>
  public const string METADATA_KEY = "whizbang.locks";

  private static readonly ConditionalWeakTable<object, IReadOnlyList<CarriedGrant>> _byMessage = [];
  private static readonly AsyncLocal<IReadOnlyList<CarriedGrant>?> _ambient = new();

  /// <summary>The grants of the receptor body running on this flow, or empty.</summary>
  public static IReadOnlyList<CarriedGrant> Current => _ambient.Value ?? [];

  /// <summary>Makes <paramref name="grants"/> the running body's grants until the returned scope is disposed.</summary>
  /// <param name="grants">The grants.</param>
  /// <returns>The scope; disposing it restores the grants before it.</returns>
  public static Scope Enter(IReadOnlyList<CarriedGrant> grants) {
    ArgumentNullException.ThrowIfNull(grants);
    var previous = _ambient.Value;
    _ambient.Value = grants;
    return new Scope(previous);
  }

  /// <summary>An entered set of grants; disposing restores the previous one.</summary>
  public readonly struct Scope : IDisposable {
    private readonly IReadOnlyList<CarriedGrant>? _previous;

    internal Scope(IReadOnlyList<CarriedGrant>? previous) => _previous = previous;

    /// <inheritdoc />
    public void Dispose() => _ambient.Value = _previous;
  }

  /// <summary>Records that <paramref name="message"/> holds or carries <paramref name="grants"/>, for what it causes.</summary>
  /// <param name="message">The message.</param>
  /// <param name="grants">The grants.</param>
  public static void Attach(object message, IReadOnlyList<CarriedGrant> grants) {
    ArgumentNullException.ThrowIfNull(message);
    ArgumentNullException.ThrowIfNull(grants);
    _byMessage.AddOrUpdate(message, grants);
  }

  /// <summary>
  /// The grants a message carries: those attached to its payload, those its hops carry, and (for the message a body is
  /// sending) the running body's, without repeats.
  /// </summary>
  /// <param name="source">The message's envelope, or null.</param>
  /// <param name="includeAmbient">Whether the running body's grants count.</param>
  /// <returns>The grants.</returns>
  public static IReadOnlyList<CarriedGrant> GrantsOf(IMessageEnvelope? source, bool includeAmbient) {
    IReadOnlyList<CarriedGrant> ambient = includeAmbient ? Current : [];
    IReadOnlyList<CarriedGrant> attached = source?.Payload is { } payload && _byMessage.TryGetValue(payload, out var onPayload) ? onPayload : [];
    var hops = FromHops(source?.Hops);
    if (attached.Count + hops.Count == 0) {
      return ambient;
    }
    return [.. ambient.Concat(attached).Concat(hops).DistinctBy(g => g.Token)];
  }

  /// <summary>The grants the latest hop that carries any carries.</summary>
  /// <param name="hops">The hops.</param>
  /// <returns>The grants, or empty.</returns>
  public static IReadOnlyList<CarriedGrant> FromHops(IReadOnlyList<MessageHop>? hops) {
    if (hops is null) {
      return [];
    }
    for (var i = hops.Count - 1; i >= 0; i--) {
      if (hops[i].Metadata is { } metadata && metadata.TryGetValue(METADATA_KEY, out var carried) && carried.ValueKind == JsonValueKind.Array) {
        return [.. carried.EnumerateArray().Select(_read)];
      }
    }
    return [];
  }

  private static CarriedGrant _read(JsonElement element) => new(
    element.GetProperty("t").GetInt64(),
    element.GetProperty("l").GetString()!,
    element.TryGetProperty("o", out var op) && op.ValueKind == JsonValueKind.String ? op.GetGuid() : null);

  /// <summary>Adds <paramref name="grants"/> to a hop's metadata; nothing when there are none.</summary>
  /// <param name="metadata">The hop's metadata so far, or null.</param>
  /// <param name="grants">The grants.</param>
  /// <returns>The metadata (a new dictionary when it was null and a grant was added).</returns>
  public static Dictionary<string, JsonElement>? Stamp(Dictionary<string, JsonElement>? metadata, IReadOnlyList<CarriedGrant> grants) {
    ArgumentNullException.ThrowIfNull(grants);
    if (grants.Count == 0) {
      return metadata;
    }
    metadata ??= [];
    metadata[METADATA_KEY] = ToJson(grants);
    return metadata;
  }

  /// <summary>
  /// Stamps the grants a new message's cause holds or carries (the running body's, and <paramref name="source"/>'s) on its
  /// hop metadata; with none, returns <paramref name="metadata"/> untouched and allocates nothing.
  /// </summary>
  /// <param name="metadata">The hop's metadata so far, or null.</param>
  /// <param name="source">The cause's envelope, or null.</param>
  /// <returns>The metadata.</returns>
  public static Dictionary<string, JsonElement>? StampFrom(Dictionary<string, JsonElement>? metadata, IMessageEnvelope? source) {
    if (_ambient.Value is not { Count: > 0 } && source is null) {
      return metadata;
    }
    return Stamp(metadata, GrantsOf(source, includeAmbient: true));
  }

  /// <summary>The grants as the hop carries them: <c>[{"t": token, "l": lock, "o": operation}]</c>.</summary>
  /// <param name="grants">The grants.</param>
  /// <returns>The JSON array.</returns>
  public static JsonElement ToJson(IReadOnlyList<CarriedGrant> grants) {
    ArgumentNullException.ThrowIfNull(grants);
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream)) {
      writer.WriteStartArray();
      foreach (var grant in grants) {
        writer.WriteStartObject();
        writer.WriteNumber("t", grant.Token);
        writer.WriteString("l", grant.LockName);
        if (grant.OperationId is { } op) {
          writer.WriteString("o", op);
        }
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
    }
    using var document = JsonDocument.Parse(stream.ToArray());
    return document.RootElement.Clone();
  }
}
