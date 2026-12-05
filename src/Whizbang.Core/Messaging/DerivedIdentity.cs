// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The one layout for ids the framework derives instead of mints. A derived id keeps its source's position (its first
/// 80 bits), then its ordinal within the derivation, and is repeatable: the same inputs always produce the same id.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Layout</strong> (UUIDv7-shaped):
/// </para>
/// <code>
///  bits   0..79   the source id's first 80 bits: its millisecond, and the generator's monotonic counter
///                 (version forced to 7 and variant to 10 when the source is not a version 7 id)
///  bits  80..91   the ordinal within the derivation, saturating at 4095
///  bits  92..127  SHA-256 of the canonical string
/// </code>
/// <para>
/// <strong>An id is identity, never a stream position (#2801).</strong> Keeping the source's millisecond and counter
/// keeps a derived id near its source in every index, and the ordinal orders the several ids one source derives (a
/// handler's emissions, a composite's children) among themselves. It orders nothing across derivations: a derived id
/// replaces its source's ordinal with its own, so every level of a cascade collapses onto the root's prefix, and the
/// ids two nested handlings derive (each counting from zero) sort by their hash bits, which are random. A stream is
/// versioned in emission order where it is written and placed by its origin's positions where it is received (#2800);
/// no ordering decision reads an id except as the last tie-break.
/// </para>
/// <para>
/// Past ordinal 4095 the field saturates: the ids still sort after every lower ordinal and stay unique, because
/// the hash covers the full ordinal, but their order among themselves is the hash's. The hash also separates
/// derivations that share a source and an ordinal (two handlers of one message): 36 bits, so a collision needs
/// about 2^36 such pairs. Two nested handlings never derive from the same canonical string (it names the source message
/// in full, and each handling's source is a different message), so their ids differ unless those 36 hash bits collide
/// between two ids that also share the root's prefix and an ordinal.
/// </para>
/// <para>
/// Used by <see cref="EmissionIdentity"/> (a handler's emissions), <see cref="CompositeChildIdentity"/> (a
/// composite's children) and <see cref="GeneratedStreamIdentity"/> (the stream a message starts, at the message's
/// own position, or at its handling's when the message's id is minted). Each caller owns its canonical prefix, so the derivations never collide.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#every-dispatch-path-derives</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivedIdentityTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivedIdentityPropertyTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EmissionIdentityTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeChildIdentityTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/GeneratedStreamIdentityTests.cs</tests>
internal static class DerivedIdentity {
  private const int MAX_ORDINAL_FIELD = 0xFFF;

  /// <summary>
  /// Derives the id that sorts at <paramref name="source"/>'s position, then at <paramref name="ordinal"/>, and
  /// whose remaining bits hash <paramref name="canonical"/>.
  /// </summary>
  internal static Guid FromCanonical(Guid source, int ordinal, string canonical) =>
    FromCanonical(source, ordinal, canonical, out _);

  /// <summary>
  /// Derives the id <see cref="FromCanonical(Guid, int, string)"/> derives, and the fingerprint of its inputs (#2832):
  /// bytes 5 to 8 of the same SHA-256, which the id does not use, read big-endian. Two derivations that reach one id
  /// from different canonical strings differ here unless 32 more bits collide, so a store that finds the id written can
  /// tell a retry of the emission (the same fingerprint) from another emission (a different one) at no second hash.
  /// </summary>
  internal static Guid FromCanonical(Guid source, int ordinal, string canonical, out int fingerprint) {
    Span<byte> id = stackalloc byte[16];
    _writeSourcePrefix(source, id);
    var field = Math.Min(ordinal, MAX_ORDINAL_FIELD);
    id[10] = (byte)(field >> 4);
    id[11] = (byte)((field & 0x0F) << 4);
    return _withHash(id, canonical, out fingerprint);
  }

  /// <summary>
  /// Derives the id that sorts exactly where <paramref name="source"/> does (its first 92 bits: millisecond, counter
  /// and ordinal) and whose last 36 bits hash <paramref name="canonical"/>: a second id for the same position, such as
  /// the stream a message starts (see <see cref="GeneratedStreamIdentity"/>).
  /// </summary>
  internal static Guid AtTheSamePosition(Guid source, string canonical) {
    Span<byte> id = stackalloc byte[16];
    _writeSourcePrefix(source, id);
    id[11] &= 0xF0;
    return _withHash(id, canonical, out _);
  }

  private static void _writeSourcePrefix(Guid source, Span<byte> id) {
    source.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));   // version 7
    id[8] = (byte)(0x80 | (id[8] & 0x3F));   // RFC variant 10xx
  }

  private static Guid _withHash(Span<byte> id, string canonical, out int fingerprint) {
    Span<byte> hash = stackalloc byte[32];
    SHA256.HashData(Encoding.UTF8.GetBytes(canonical), hash);
    id[11] |= (byte)(hash[0] & 0x0F);
    hash[1..5].CopyTo(id[12..]);
    fingerprint = BinaryPrimitives.ReadInt32BigEndian(hash[5..9]);
    return new Guid(id, bigEndian: true);
  }
}
