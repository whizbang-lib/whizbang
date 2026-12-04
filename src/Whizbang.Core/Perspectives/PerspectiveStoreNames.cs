// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The store of a read model (#2773): the table that holds its rows behind its read contract. A read model's name
/// (<c>wh_per_&lt;model&gt;</c>, or its <c>[PerspectiveTable]</c> name) is a view the framework keeps over
/// <c>&lt;name&gt;__store</c>, and every statement of the framework's own addresses the store. A name a consumer hands
/// the framework (a Dapper store's table, a collective table) is the read model's name, and is resolved here.
/// </summary>
/// <remarks>
/// The generators' rule (<c>PerspectiveTableNaming.StoreName</c>), repeated because a runtime assembly cannot use a
/// generator's: the name followed by <c>__store</c> when it fits in PostgreSQL's 63-byte identifiers, otherwise its first
/// 54 characters and a 32-bit FNV-1a digest of the whole. A test fails when the two differ.
/// A store shortened that way carries no suffix, so its read model's name cannot be derived from it (#2799): the
/// generated module initializer of each assembly that declares read models registers both names (<see cref="Register"/>),
/// and a registered name is resolved from that record before any rule is applied.
/// </remarks>
/// <docs>fundamentals/perspectives/read-contract</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreNamesTests.cs</tests>
public static class PerspectiveStoreNames {
  /// <summary>The suffix of a read model's store.</summary>
  public const string STORE_SUFFIX = "__store";

  private const int IDENTIFIER_LIMIT = 63;

  private static readonly ConcurrentDictionary<string, string> _storesByContract = new(StringComparer.Ordinal);
  private static readonly ConcurrentDictionary<string, string> _contractsByStore = new(StringComparer.Ordinal);

  /// <summary>
  /// Records a read model's name and its store's, as the schema generators named them (#2799). Called from generated
  /// module initializers, once per table; a later registration of either name replaces the earlier.
  /// </summary>
  /// <param name="contract">The read model's name.</param>
  /// <param name="store">Its store's name.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreNamesTests.cs:AReadModelOver56Bytes_ResolvesBothWays_FromItsRegisteredNamesAsync</tests>
  public static void Register(string contract, string store) {
    ArgumentException.ThrowIfNullOrWhiteSpace(contract);
    ArgumentException.ThrowIfNullOrWhiteSpace(store);
    _storesByContract[contract] = store;
    _contractsByStore[store] = contract;
  }

  /// <summary>
  /// The store of the read model named <paramref name="table"/>; a name that is already a store is returned as it is.
  /// A registered name (<see cref="Register"/>) is resolved from the record.
  /// </summary>
  /// <param name="table">The read model's name, or its store's.</param>
  /// <returns>The store's name.</returns>
  public static string Of(string table) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    if (_storesByContract.TryGetValue(table, out var registered)) {
      return registered;
    }
    if (_contractsByStore.ContainsKey(table) || table.EndsWith(STORE_SUFFIX, StringComparison.Ordinal)) {
      return table;
    }
    var name = table + STORE_SUFFIX;
    if (name.Length <= IDENTIFIER_LIMIT) {
      return name;
    }
    var hash = 2166136261u;
    foreach (var c in name) {
      hash = (hash ^ c) * 16777619u;
    }
    var suffix = "_" + hash.ToString("x8", CultureInfo.InvariantCulture);
    return name[..(IDENTIFIER_LIMIT - suffix.Length)] + suffix;
  }

  /// <summary>
  /// The read model's name a store was named after, which its indexes and constraints are named after too: the store's
  /// name less <see cref="STORE_SUFFIX"/>. A registered store (<see cref="Register"/>) resolves to the name recorded with
  /// it, which a store shortened with a digest needs; any other name without the suffix is returned as it is.
  /// </summary>
  /// <param name="table">A store's name.</param>
  /// <returns>The read model's name.</returns>
  public static string ContractOf(string table) {
    ArgumentException.ThrowIfNullOrWhiteSpace(table);
    if (_contractsByStore.TryGetValue(table, out var registered)) {
      return registered;
    }
    return table.EndsWith(STORE_SUFFIX, StringComparison.Ordinal) ? table[..^STORE_SUFFIX.Length] : table;
  }
}
