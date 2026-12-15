// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// An unwrapped data-encryption key for one (subject, class, purpose): an opaque, stable key id, its version and 32 bytes
/// of AES-256 key material. A protected value's envelope names the key id and version, never the subject, so a key can be
/// moved between stores or re-versioned without touching the data.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#subject-keys</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRefTests.cs</tests>
public sealed class SubjectKey {
  /// <summary>The length of the key material, in bytes (AES-256).</summary>
  public const int KEY_BYTES = 32;

  /// <summary>Creates a key.</summary>
  /// <param name="dekId">The key's stable, opaque id.</param>
  /// <param name="version">The key's version, at least 1.</param>
  /// <param name="material">The key material, <see cref="KEY_BYTES"/> long.</param>
  /// <exception cref="ArgumentException">The id is empty, the version below 1 or the material the wrong length.</exception>
  public SubjectKey(Guid dekId, int version, ReadOnlyMemory<byte> material) {
    if (dekId == Guid.Empty) {
      throw new ArgumentException("A subject key needs an id.", nameof(dekId));
    }
    if (version < 1) {
      throw new ArgumentException("A subject key's version is at least 1.", nameof(version));
    }
    if (material.Length != KEY_BYTES) {
      throw new ArgumentException($"A subject key is {KEY_BYTES} bytes.", nameof(material));
    }
    DekId = dekId;
    Version = version;
    Material = material.ToArray();
  }

  /// <summary>The key's stable, opaque id.</summary>
  public Guid DekId { get; }

  /// <summary>The key's version.</summary>
  public int Version { get; }

  /// <summary>The key material.</summary>
  public ReadOnlyMemory<byte> Material { get; }

  /// <summary>
  /// When this version became current (#3089): the key's creation for its first version, its rotation for a later one;
  /// <see langword="null"/> when the store did not say. An eager re-encryption waits for every process to have stopped
  /// sealing under the version before it retires it.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
  public DateTimeOffset? CreatedAt { get; init; }

  /// <summary>Creates a new random key with a new id, at version 1.</summary>
  /// <returns>The key.</returns>
  public static SubjectKey CreateRandom() =>
    new(Whizbang.Core.ValueObjects.TrackedGuid.New(), 1, System.Security.Cryptography.RandomNumberGenerator.GetBytes(KEY_BYTES));
}
