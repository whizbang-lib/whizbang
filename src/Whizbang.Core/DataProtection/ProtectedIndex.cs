// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Hashed lookups on protected perspective model members (#2918): the keyed hash an indexed member stores beside its sealed
/// value, and the hash a lens query compares it with. The hash is HMAC-SHA256 under the member's index key (one per class
/// and purpose, held in the key store) over the value's persistence form, so equal values hash equal for every subject.
/// </summary>
/// <remarks>
/// A lens query never calls these itself: the protected query rewrite replaces <c>row.Data.Member == value</c> with a
/// comparison of <see cref="Stored"/> and <see cref="Hash"/>, and the query pipeline evaluates the hash on the client as a
/// query parameter, so the index key never reaches the database and a query shape is compiled once for every value.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ProtectedIndex {
  private static readonly Lock _gate = new();
  private static long _builtForGeneration = -1;
  private static JsonSerializerOptions? _persistence;

  /// <summary>
  /// The hash an indexed member holding <paramref name="value"/> stores, under the index key of
  /// (<paramref name="dataClass"/>, <paramref name="purpose"/>) of the flow's leases; <see langword="null"/> for a null
  /// value, which is stored as null and so matches no hash.
  /// </summary>
  /// <param name="dataClass">The member's data class.</param>
  /// <param name="purpose">The member's purpose, or <see langword="null"/>.</param>
  /// <param name="value">The value looked up.</param>
  /// <param name="valueType">The member's type, which the value is hashed as.</param>
  /// <returns>The hash, base64, or <see langword="null"/>.</returns>
  /// <exception cref="ProtectedDataException">The flow names no service keys (outside a lens query).</exception>
  public static string? Hash(string dataClass, string? purpose, object? value, Type valueType) {
    ArgumentNullException.ThrowIfNull(valueType);
    if (value is null) {
      return null;
    }
    var leases = ProtectedDocuments.Current ?? throw new ProtectedDataException(
      "A hashed lookup on a protected perspective model member was evaluated outside a lens query, which names the "
      + "service's keys for the queries it hands out.");
    return Compute(leases.IndexKeyFor(new ProtectedIndexSlice(dataClass, purpose)), Canonical(value, valueType));
  }

  /// <summary>The hashes of <paramref name="values"/>, for a <c>Contains</c> lookup over a list of values.</summary>
  /// <param name="dataClass">The member's data class.</param>
  /// <param name="purpose">The member's purpose, or <see langword="null"/>.</param>
  /// <param name="values">The values looked up.</param>
  /// <param name="valueType">The member's type.</param>
  /// <returns>One hash per value, <see langword="null"/> for a null value.</returns>
  public static string?[] HashAll(string dataClass, string? purpose, IEnumerable? values, Type valueType) {
    List<string?> hashes = [];
    if (values is not null) {
      foreach (var value in values) {
        hashes.Add(Hash(dataClass, purpose, value, valueType));
      }
    }
    return [.. hashes];
  }

  /// <summary>
  /// Stands for the hash an indexed member stores, in a lens query the protected rewrite produced; the database driver
  /// translates it to the stored hash. It has no value on the client.
  /// </summary>
  /// <param name="member">The member.</param>
  /// <returns>Never returns.</returns>
  /// <exception cref="InvalidOperationException">Always: it is only translated, never run.</exception>
  public static string? Stored(object? member) {
    _ = member;
    throw new InvalidOperationException(
      $"{nameof(ProtectedIndex)}.{nameof(Stored)} stands for a stored hash in a lens query and is translated by the database "
      + "driver; it has no value on the client.");
  }

  /// <summary>HMAC-SHA256 of <paramref name="canonical"/> under <paramref name="key"/>, base64.</summary>
  internal static string Compute(SubjectKey key, ReadOnlySpan<byte> canonical) =>
    Convert.ToBase64String(HMACSHA256.HashData(key.Material.Span, canonical));

  /// <summary>The bytes a value is hashed over: its persistence form, the same whoever writes or looks it up.</summary>
  internal static byte[] Canonical(object? value, Type valueType) =>
    JsonSerializer.SerializeToUtf8Bytes(value, _persistenceOptions().GetTypeInfo(valueType));

  internal static JsonSerializerOptions PersistenceOptions() => _persistenceOptions();

  private static JsonSerializerOptions _persistenceOptions() {
    var generation = JsonContextRegistry.Generation;
    lock (_gate) {
      if (_persistence is null || _builtForGeneration != generation) {
        _persistence = JsonContextRegistry.CreateCombinedOptions(SerializationProfile.Persistence);
        _builtForGeneration = generation;
      }
      return _persistence;
    }
  }
}
