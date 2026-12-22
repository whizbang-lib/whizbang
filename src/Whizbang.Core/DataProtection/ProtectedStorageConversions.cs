// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The protected members of perspective models whose rows are not settled in the stored form this instance writes
/// (#3186): a member whose storage changed (on the member, or through
/// <c>Whizbang:DataProtection:DefaultProjectionStorage</c>), or whose recorded form another instance changed, until a
/// rebuild has rewritten every row. The query guards treat such a member as ciphertext: it is opened on read and never
/// projected, filtered or ordered by the database, so a row still holding the other form is never handed back as the
/// value or compared as one.
/// </summary>
/// <remarks>
/// One instance per service, held by <see cref="ProtectedPayloadLeases.Conversions"/>. The Postgres drivers fill it from
/// the service's record of each member's form at start and on an interval; a service with no such record leaves it empty,
/// and every member then follows its own storage. Replaced whole, so a reader never sees half of an update.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageConversionsTests.cs</tests>
public sealed class ProtectedStorageConversions {
  private volatile FrozenSet<(Type Model, string Member)> _unsettled = FrozenSet<(Type Model, string Member)>.Empty;

  /// <summary>The members not settled, as last replaced.</summary>
  public IReadOnlyCollection<(Type Model, string Member)> Unsettled => _unsettled;

  /// <summary>Replaces the members not settled with <paramref name="unsettled"/>.</summary>
  /// <param name="unsettled">Each model and member name whose rows may hold another form.</param>
  public void Replace(IEnumerable<(Type Model, string Member)> unsettled) {
    ArgumentNullException.ThrowIfNull(unsettled);
    _unsettled = unsettled.ToFrozenSet();
  }

  /// <summary>Whether <paramref name="member"/> of <paramref name="model"/> is not settled.</summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="member">The member's CLR name.</param>
  /// <returns>Whether its rows may hold another form.</returns>
  public bool IsUnsettled(Type model, string member) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(member);
    return _unsettled.Contains((model, member));
  }

  /// <summary>
  /// How a query treats <paramref name="member"/> of <paramref name="model"/>: as ciphertext when it is stored so, or when
  /// its rows are not settled; as plaintext only when it is stored as plaintext and settled.
  /// </summary>
  /// <param name="model">The perspective model that declares the member.</param>
  /// <param name="member">The protected member.</param>
  /// <param name="serviceDefault">The service's default projection storage.</param>
  /// <returns><see cref="ProtectedStorage.Plaintext"/> or <see cref="ProtectedStorage.Ciphertext"/>.</returns>
  public ProtectedStorage QueryStorageOf(Type model, ProtectedMember member, ProtectedStorage serviceDefault) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(member);
    return member.StorageUnder(serviceDefault) == ProtectedStorage.Plaintext && !_unsettled.Contains((model, member.Name))
      ? ProtectedStorage.Plaintext
      : ProtectedStorage.Ciphertext;
  }
}
