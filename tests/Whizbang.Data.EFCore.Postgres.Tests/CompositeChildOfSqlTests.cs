// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3216: <c>_wh_composite_child_of</c> recognizes a composite's derived child in SQL exactly as
/// <see cref="CompositeChildIdentity.ForChild(Guid, int, string)"/> derives it in C#: the composite's first 80 bits, the
/// ordinal the id carries, and the hash of the composite, the ordinal and the type. Any other id, cause or type answers
/// NULL. A child past the saturated ordinal is recognized by its composite's prefix and the saturated field, as the C#
/// twin recognizes it (#3216).
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1511_ACompositeChildTakesTheTopOfItsCompositesPlace.sql</code-under-test>
[Category("Shard3")]
public class CompositeChildOfSqlTests : EFCoreTestBase {
  private static readonly string[] _types = [
    "Orders.Contracts.LineAdded, Orders.Contracts",
    "Whizbang.Tests.OriginMarksProbeEvent",
    "Ns.Outer+Nested, Asm",
    "Ns.Generic`1[[Ns.Arg, Asm]], Asm",
  ];

  [Test]
  public async Task CompositeChildOf_IsTheCSharpDerivation_ForEveryOrdinalAndType_AndNullOtherwiseAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var rng = new Random(3216);
    var checkedCount = 0;
    for (var round = 0; round < 40; round++) {
      var composite = _v7(rng);
      // A composite whose own id is not version 7 is forced to it in the child's prefix, as the derivation does.
      if (round % 5 == 0) {
        composite = Guid.ParseExact(composite.ToString("N")[..12] + "4" + composite.ToString("N")[13..16] + "c" + composite.ToString("N")[17..], "N");
      }
      foreach (var type in _types) {
        // #3216: 4095 is the saturated field, recognized by the composite's prefix whatever the type (below).
        foreach (var ordinal in new[] { 0, 1, rng.Next(2, 4094), 4094 }) {
          var child = CompositeChildIdentity.ForChild(composite, ordinal, type);
          // The stored type name is the normalized one (normalize_event_type), the form the C# hash reads.
          var stored = EventTypeMatchingHelper.NormalizeTypeName(type);
          await Assert.That(await _childOfAsync(conn, child, composite, stored)).IsEqualTo(composite)
            .Because($"{type} at ordinal {ordinal}: the derivation is recognized");
          await Assert.That(await _childOfAsync(conn, child, composite, stored + "X")).IsNull()
            .Because("another type derives another id");
          await Assert.That(await _childOfAsync(conn, child, _v7(rng), stored)).IsNull()
            .Because("another composite derives another id");
          checkedCount++;
        }
      }
      var emission = EmissionIdentity.Derive(composite, "svc", "H", _types[0], 0);
      await Assert.That(await _childOfAsync(conn, emission, composite, _types[0])).IsNull()
        .Because("an emission of the same cause shares its 80 bits and is no child");
      foreach (var saturated in new[] { 4096, 5000, 9999 }) {
        await Assert.That(await _childOfAsync(conn, CompositeChildIdentity.ForChild(composite, saturated, _types[0]), composite, _types[0]))
          .IsEqualTo(composite)
          .Because("past ordinal 4095 the id carries the saturated field under the composite's prefix, which recognizes it (#3216)");
        await Assert.That(await _childOfAsync(conn, CompositeChildIdentity.ForChild(composite, saturated, _types[0]), _v7(rng), _types[0]))
          .IsNull();
      }
    }
    await Assert.That(await _childOfAsync(conn, CompositeChildIdentity.ForChild(_v7(rng), 0, _types[0]), Guid.Empty, _types[0])).IsNull();
    await Assert.That(checkedCount).IsEqualTo(40 * 4 * 4);
  }

  /// <summary>
  /// #3216: the id a composite's child without a position is placed by is its composite's, raised to the top of the
  /// composite's ordinal (the last 36 bits set), in SQL exactly as in C#.
  /// </summary>
  [Test]
  public async Task CompositePlace_IsTheCompositesIdAtTheTopOfItsOrdinal_AsInCSharpAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var rng = new Random(3217);
    for (var round = 0; round < 20; round++) {
      var composite = _v7(rng);
      await using var cmd = new NpgsqlCommand("SELECT _wh_composite_place(@c)", conn);
      cmd.Parameters.AddWithValue("c", composite);
      var place = (Guid)(await cmd.ExecuteScalarAsync())!;
      await Assert.That(place.ToString("N")).IsEqualTo(composite.ToString("N")[..23] + "fffffffff")
        .Because("CompositeChildIdentity.PlaceOf in C# is the same: the first 92 bits, every hash bit set (its own test)");
    }
    await using var none = new NpgsqlCommand("SELECT _wh_composite_place(NULL)", conn);
    await Assert.That(await none.ExecuteScalarAsync()).IsEqualTo(DBNull.Value);
  }

  private static async Task<Guid?> _childOfAsync(NpgsqlConnection conn, Guid eventId, Guid causation, string type) {
    await using var cmd = new NpgsqlCommand("SELECT _wh_composite_child_of(@e, @c, @t)", conn);
    cmd.Parameters.AddWithValue("e", eventId);
    cmd.Parameters.AddWithValue("c", causation);
    cmd.Parameters.AddWithValue("t", type);
    return await cmd.ExecuteScalarAsync() is Guid g ? g : null;
  }

  private static Guid _v7(Random rng) {
    var bytes = new byte[16];
    rng.NextBytes(bytes);
    bytes[6] = (byte)(0x70 | (bytes[6] & 0x0F));
    bytes[8] = (byte)(0x80 | (bytes[8] & 0x3F));
    return new Guid(bytes, bigEndian: true);
  }
}
