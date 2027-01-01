// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// How a <see cref="ProtectedAttribute">protected</see> member of a perspective model is stored in its projection row.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Ciphertext"/> keeps the value sealed under its subject's key in the row, so the database never holds it in
/// the clear and destroying the key erases it there with no rewrite; the database cannot filter, sort, group or join on
/// it. <see cref="Plaintext"/> stores the value as an ordinary member, queryable as any other, and erased by a rebuild
/// that redacts it.
/// </para>
/// <para>
/// A member that names neither takes the service's default, <c>Whizbang:DataProtection:DefaultProjectionStorage</c>,
/// whose shipped value is <see cref="Ciphertext"/>. Readers accept both stored forms for every protected member, so
/// changing the default on a running service never breaks a row already written: new writes take the new form, and a
/// rebuild converts the rest.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
public enum ProtectedStorage {
  /// <summary>The service's default, <c>Whizbang:DataProtection:DefaultProjectionStorage</c> (shipped: <see cref="Ciphertext"/>).</summary>
  ServiceDefault = 0,

  /// <summary>Stored as an ordinary, queryable member; erased by a rebuild that redacts it.</summary>
  Plaintext = 1,

  /// <summary>Stored sealed under the subject's key; erased by destroying the key; never filtered, sorted, grouped or joined on.</summary>
  Ciphertext = 2,
}
