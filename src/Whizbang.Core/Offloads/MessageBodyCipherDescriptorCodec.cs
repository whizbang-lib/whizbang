// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Whizbang.Core.Generated;

namespace Whizbang.Core.Offloads;

/// <summary>
/// The stored form of a <see cref="MessageBodyCipherDescriptor"/> kept beside an offloaded body (#2792): the descriptor's
/// JSON, as the claim carries it, base64 encoded so it fits a metadata value (Azure Blob metadata is ASCII header text).
/// A store writes it under <see cref="METADATA_KEY"/> at upload and rewrites it on a re-wrap; the body's bytes never
/// change.
/// </summary>
/// <remarks>
/// The stored copy is not covered by the claim's content hash, so a receiver accepts it only when it describes the same
/// body as the claim's copy (cipher, algorithms, format and nonce); only the key id and the wrapped key may differ. An
/// unreadable stored copy is an integrity failure, never a silent fallback.
/// </remarks>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/StoredCipherDescriptorTests.cs:Codec_RoundTripsADescriptor_AndRefusesGarbageAsync</tests>
public static class MessageBodyCipherDescriptorCodec {
#pragma warning disable CA1707
  /// <summary>The metadata key the built-in stores keep the descriptor under.</summary>
  public const string METADATA_KEY = "whizbang_cipher";
#pragma warning restore CA1707

  /// <summary>Encodes a descriptor for storage beside its body.</summary>
  /// <param name="descriptor">The descriptor.</param>
  /// <returns>Base64 of the descriptor's JSON.</returns>
  public static string Encode(MessageBodyCipherDescriptor descriptor) {
    ArgumentNullException.ThrowIfNull(descriptor);
    return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(descriptor, InfrastructureJsonContext.Default.MessageBodyCipherDescriptor));
  }

  /// <summary>Decodes a stored descriptor; null or empty means the store holds none.</summary>
  /// <param name="stored">The stored value.</param>
  /// <returns>The descriptor, or null when none is stored.</returns>
  /// <exception cref="CryptographicException">The stored value is not a descriptor: it was altered or corrupted.</exception>
  public static MessageBodyCipherDescriptor? Decode(string? stored) {
    if (string.IsNullOrEmpty(stored)) {
      return null;
    }
    MessageBodyCipherDescriptor? descriptor;
    try {
      descriptor = JsonSerializer.Deserialize(Convert.FromBase64String(stored), InfrastructureJsonContext.Default.MessageBodyCipherDescriptor);
    } catch (Exception ex) when (ex is FormatException or JsonException) {
      throw new CryptographicException("The cipher descriptor stored beside the body is unreadable: it was altered or corrupted.", ex);
    }
    return descriptor ?? throw new CryptographicException("The cipher descriptor stored beside the body is empty: it was altered or corrupted.");
  }
}
