// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The row-key parts of one keyed perspective row, in <see cref="RowKeyAttribute.Order"/>, without the stream. Two keys
/// are equal when their parts are equal in order, so a key identifies one row of a stream.
/// </summary>
/// <remarks>
/// The generated runner builds it from what a <c>RowKey(TEvent)</c> returns, and the generated typed lookups from their
/// arguments; the keyed store binds each part to its key column.
/// </remarks>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs</tests>
public sealed class KeyedRowKey : IEquatable<KeyedRowKey> {
  private readonly object[] _parts;

  /// <summary>A key of the given parts, in their row-key order.</summary>
  /// <param name="parts">One value per <see cref="RowKeyAttribute"/>, none null.</param>
  /// <exception cref="ArgumentException">No part is given, or a part is null.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs:New_WithNoParts_ThrowsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs:New_WithANullPart_ThrowsAsync</tests>
  public KeyedRowKey(params object[] parts) {
    ArgumentNullException.ThrowIfNull(parts);
    if (parts.Length == 0) {
      throw new ArgumentException("A row key has at least one part.", nameof(parts));
    }
    if (Array.IndexOf(parts, null) >= 0) {
      throw new ArgumentException("A row-key part is never null: its column is part of the primary key.", nameof(parts));
    }
    _parts = (object[])parts.Clone();
  }

  /// <summary>The number of parts.</summary>
  public int Count => _parts.Length;

  /// <summary>The part at <paramref name="index"/>, in row-key order.</summary>
  /// <param name="index">The part's zero-based position.</param>
  public object this[int index] => _parts[index];

  /// <summary>The parts, in row-key order.</summary>
  public IReadOnlyList<object> Parts => _parts;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs:Equals_TheSamePartsInTheSameOrder_AreEqualAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs:Equals_DifferentPartsOrOrderOrCount_AreNotEqualAsync</tests>
  public bool Equals(KeyedRowKey? other) {
    if (other is null || other._parts.Length != _parts.Length) {
      return false;
    }
    for (var i = 0; i < _parts.Length; i++) {
      if (!_parts[i].Equals(other._parts[i])) {
        return false;
      }
    }
    return true;
  }

  /// <inheritdoc />
  public override bool Equals(object? obj) => Equals(obj as KeyedRowKey);

  /// <inheritdoc />
  public override int GetHashCode() {
    var hash = new HashCode();
    foreach (var part in _parts) {
      hash.Add(part);
    }
    return hash.ToHashCode();
  }

  /// <summary>The parts, as <c>(a, b)</c>.</summary>
  /// <returns>The key's rendering for logs and messages.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedRowKeyTests.cs:ToString_ListsThePartsInOrderAsync</tests>
  public override string ToString() => "(" + string.Join(", ", _parts) + ")";
}
