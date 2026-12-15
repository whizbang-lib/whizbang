// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The keys a perspective document's protected members are sealed and opened with (#2918). The perspective pipeline (the
/// workers that apply, rebuild and snapshot models, the perspective stores and the lens queries) names the service's
/// <see cref="ProtectedPayloadLeases"/> for the flow it runs; the generated converter of each protected model member and the
/// document readers of the data packages resolve keys through it.
/// </summary>
/// <remarks>
/// <para>
/// A document is read by readers that see one value at a time (Entity Framework's document reader among them), so a sealed
/// document value names its key, (subject, class, purpose), and a reader resolves the key itself: from the entered lease
/// when it holds it, otherwise from the service's key cache. A key the store no longer holds (destroyed) reads as the
/// value's default, so the model still materializes with the value redacted.
/// </para>
/// <para>
/// Readers accept both stored forms of every protected member, sealed and plaintext, so a member whose storage changed (a
/// flipped service default, an edited attribute) reads every row already written; a rebuild rewrites the rows in the
/// new form.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedDocumentFieldConverterTests.cs</tests>
public static class ProtectedDocuments {
  private static readonly AsyncLocal<ProtectedPayloadLeases?> _leases = new();

  /// <summary>
  /// Names the leases protected document members are sealed and opened with for the rest of this flow. Called by the
  /// perspective pipeline, never by application code.
  /// </summary>
  /// <param name="leases">The service's leases.</param>
  public static void Use(ProtectedPayloadLeases leases) {
    ArgumentNullException.ThrowIfNull(leases);
    _leases.Value = leases;
  }

  /// <summary>The leases this flow names, or <see langword="null"/> outside the perspective pipeline.</summary>
  public static ProtectedPayloadLeases? Current => _leases.Value;

  // The subject ids of the model whose protected member is about to be written. Serialization is synchronous: the
  // serializer reads a member through its getter and writes it at once, on the same thread, so the getter names the owner
  // and the member's converter takes it. Taken, never peeked, so a value is never sealed under another model's subject.
  [ThreadStatic]
  private static Guid?[]? _pendingOwner;

  [ThreadStatic]
  private static bool _ownerPending;

  /// <summary>
  /// Called by generated code: wraps a protected model member's getter so the member's converter knows the model it is
  /// written from, and so its subject.
  /// </summary>
  /// <param name="get">The member's getter.</param>
  /// <returns>The getter, naming the owner of each value it returns.</returns>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static Func<object, object?> Owned(Func<object, object?> get) {
    ArgumentNullException.ThrowIfNull(get);
    return owner => {
      var value = get(owner);
      // A null value is written by the serializer itself, never by the converter, so it names no owner.
      if (value is not null) {
        _pendingOwner = ProtectedTypes.SubjectSlotsOf(owner);
        _ownerPending = true;
      }
      return value;
    };
  }

  /// <summary>
  /// Reads a protected document member's stored value, sealed or plaintext: the one reading rule every document reader
  /// shares.
  /// </summary>
  /// <typeparam name="T">The value's type.</typeparam>
  /// <param name="stored">The stored value.</param>
  /// <param name="info">The metadata the value itself is read with.</param>
  /// <returns>The value; the type's default when its key was destroyed.</returns>
  /// <exception cref="ProtectedDataException">A sealed value is read outside the perspective pipeline.</exception>
  public static T? Read<T>(JsonElement stored, JsonTypeInfo<T> info) {
    ArgumentNullException.ThrowIfNull(info);
    if (!ProtectedEnvelopeJson.IsEnvelope(stored)) {
      // Written as plaintext: by a member stored so, or before its storage changed.
      return stored.Deserialize(info);
    }
    var envelope = ProtectedEnvelopeJson.Read(stored);
    if (SubjectKeyLeaseScope.Current is { } frame && frame.Lease.FindKey(envelope.DekId, envelope.KeyVersion) is { } held) {
      return JsonSerializer.Deserialize(frame.Cipher.Decrypt(held, envelope), info);
    }
    var leases = _leases.Value ?? throw _outsideThePipeline("read", TypeNameFormatter.DisplayName(typeof(T)) + " value");
    var reference = ProtectedEnvelopeJson.KeyOf(stored) ?? throw new ProtectedDataException(
      $"A sealed {TypeNameFormatter.DisplayName(typeof(T))} value in a perspective document names no key: it was sealed in a "
      + "message's form, which only the message's own reader can open.");
    // A key the store no longer holds, or holds anew under another id, was destroyed: the value is erased.
    if (leases.KeyForRead(reference, envelope.DekId, envelope.KeyVersion) is not { } key) {
      return default;
    }
    return JsonSerializer.Deserialize(leases.Cipher.Decrypt(key, envelope), info);
  }

  /// <summary>
  /// Resolves, with this flow's keys, the keys the sealed values of a stored <paramref name="documentType"/> name, and leaves
  /// them cached: what a reader of a stored perspective document or snapshot does before it deserializes it, so the
  /// synchronous document converter never waits for the key store.
  /// </summary>
  /// <param name="documentType">The stored document's model type; only a protected perspective model is read for keys.</param>
  /// <param name="stored">The stored document's JSON text.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys that exist are cached.</returns>
  /// <docs>fundamentals/security/subject-data-protection#reading-protected-projections</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedModelKeyPrefetchTests.cs</tests>
  public static ValueTask PrefetchStoredKeysAsync(Type documentType, string stored, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(documentType);
    ArgumentNullException.ThrowIfNull(stored);
    return _leases.Value is null || !ProtectedTypes.IsDocument(documentType)
      ? default
      : PrefetchStoredKeysAsync(documentType, JsonElement.Parse(stored), cancellationToken);
  }

  /// <summary>
  /// Resolves, with this flow's keys, the keys the sealed values of a stored <paramref name="documentType"/> name, and leaves
  /// them cached, before the document is deserialized.
  /// </summary>
  /// <param name="documentType">The stored document's model type; only a protected perspective model is read for keys.</param>
  /// <param name="stored">The stored document.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the keys that exist are cached.</returns>
  /// <docs>fundamentals/security/subject-data-protection#reading-protected-projections</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedModelKeyPrefetchTests.cs</tests>
  public static ValueTask PrefetchStoredKeysAsync(Type documentType, JsonElement stored, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(documentType);
    if (_leases.Value is not { } leases || !ProtectedTypes.IsDocument(documentType)) {
      return default;
    }
    var refs = new HashSet<SubjectKeyRef>();
    CollectKeyReferences(stored, refs);
    return leases.PrefetchStoredKeysAsync(refs, cancellationToken);
  }

  /// <summary>
  /// Adds the key every sealed document value inside <paramref name="stored"/> names to <paramref name="refs"/>: what an
  /// asynchronous lens query resolves before it materializes the rows it read.
  /// </summary>
  /// <param name="stored">A stored document, or any part of one.</param>
  /// <param name="refs">The keys found so far.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void CollectKeyReferences(JsonElement stored, ISet<SubjectKeyRef> refs) {
    ArgumentNullException.ThrowIfNull(refs);
    switch (stored.ValueKind) {
      case JsonValueKind.Object when ProtectedEnvelopeJson.IsEnvelope(stored):
        if (ProtectedEnvelopeJson.KeyOf(stored) is { } reference) {
          refs.Add(reference);
        }
        break;
      case JsonValueKind.Object:
        foreach (var property in stored.EnumerateObject()) {
          CollectKeyReferences(property.Value, refs);
        }
        break;
      case JsonValueKind.Array:
        foreach (var item in stored.EnumerateArray()) {
          CollectKeyReferences(item, refs);
        }
        break;
      default:
        break;
    }
  }

  /// <summary>Writes a protected document member's value in the storage it resolves to.</summary>
  internal static void Write<T>(Utf8JsonWriter writer, ProtectedMember member, T value, JsonTypeInfo<T> inner) {
    // Taken first, whatever the storage, so an owner named for this value is never left for another.
    var owned = _ownerPending;
    var subjects = _pendingOwner;
    _ownerPending = false;
    _pendingOwner = null;
    var leases = _leases.Value;
    if (member.Storage != ProtectedStorage.Plaintext && leases is null) {
      throw _outsideThePipeline("written", $"member '{member.Name}'");
    }
    if (member.StorageUnder(leases?.DefaultProjectionStorage ?? ProtectedStorage.Plaintext) == ProtectedStorage.Plaintext) {
      JsonSerializer.Serialize(writer, value, inner);
      return;
    }
    if (!owned || subjects is null) {
      throw new ProtectedDataException(
        $"Protected member '{member.Name}' was written outside the model that declares it, so its subject is unknown.");
    }
    var subject = ProtectedTypes.SubjectAt(subjects, member.SubjectIndex)
      ?? throw new ProtectedDataException(
        $"Protected member '{member.Name}' is sealed under its subject's key, but the model's subject id is not set.");
    var reference = new SubjectKeyRef(subject, member.DataClass, member.Purpose);
    var frame = SubjectKeyLeaseScope.Current;
    var cipher = leases!.Cipher;
    var key = frame?.Lease[reference] ?? leases.KeyForWrite(reference);
    // An indexed member's hash is over the value's persistence form, the form a lookup hashes the value it looks for in.
    var hash = member.Indexed
      ? ProtectedIndex.Compute(leases.IndexKeyFor(member.Slice), ProtectedIndex.Canonical(value, typeof(T)))
      : null;
    ProtectedEnvelopeJson.Write(writer, cipher.Encrypt(key, JsonSerializer.SerializeToUtf8Bytes(value, inner)), reference, hash);
  }

  private static ProtectedDataException _outsideThePipeline(string action, string what) =>
    new($"A protected perspective document {what} was {action} outside the perspective pipeline. Sealed values are never "
      + "written in plaintext or read without their keys: the perspective workers, the perspective stores and the lens "
      + "queries name the service's keys for the documents they write and read, so this is a call that bypassed them.");
}
