// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.Keyed;

/// <summary>A keyed perspective row's key parts (#3013): equal when the same parts come in the same order.</summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/KeyedRowKey.cs</code-under-test>
public class KeyedRowKeyTests {
  private static readonly Guid _level = Guid.Parse("0197a000-0000-7000-8000-000000000001");
  private static readonly Guid _criterion = Guid.Parse("0197a000-0000-7000-8000-000000000002");

  [Test]
  public async Task Equals_TheSamePartsInTheSameOrder_AreEqualAsync() {
    var key = new KeyedRowKey(_level, _criterion);
    var same = new KeyedRowKey(_level, _criterion);

    await Assert.That(key.Equals(same)).IsTrue();
    await Assert.That(key.Equals((object)same)).IsTrue();
    await Assert.That(key.GetHashCode()).IsEqualTo(same.GetHashCode());
    await Assert.That(key.Count).IsEqualTo(2);
    await Assert.That(key[1]).IsEqualTo(_criterion);
    await Assert.That(key.Parts).IsEquivalentTo(new object[] { _level, _criterion });
  }

  [Test]
  public async Task Equals_DifferentPartsOrOrderOrCount_AreNotEqualAsync() {
    var key = new KeyedRowKey(_level, _criterion);

    await Assert.That(key.Equals(new KeyedRowKey(_criterion, _level))).IsFalse().Because("the order is the key's");
    await Assert.That(key.Equals(new KeyedRowKey(_level))).IsFalse();
    await Assert.That(key.Equals(new KeyedRowKey(_level, "other"))).IsFalse();
    await Assert.That(key.Equals((KeyedRowKey?)null)).IsFalse();
    object notAKey = "not a key";
    await Assert.That(new KeyedRowKey(_level, _criterion).Equals(notAKey)).IsFalse();
  }

  [Test]
  public async Task New_KeepsACopyOfTheParts_SoTheCallersArrayCannotChangeItAsync() {
    object[] parts = [_level];
    var key = new KeyedRowKey(parts);

    parts[0] = _criterion;

    await Assert.That(key[0]).IsEqualTo(_level);
  }

  [Test]
  public async Task New_WithNoParts_ThrowsAsync() {
    await Assert.That(() => new KeyedRowKey()).Throws<ArgumentException>();
    await Assert.That(() => new KeyedRowKey(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task New_WithANullPart_ThrowsAsync() {
    await Assert.That(() => new KeyedRowKey(_level, null!)).Throws<ArgumentException>();
  }

  [Test]
  public async Task ToString_ListsThePartsInOrderAsync() {
    await Assert.That(new KeyedRowKey("a", 7).ToString()).IsEqualTo("(a, 7)");
  }
}
