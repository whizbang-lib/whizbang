// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Client;

/// <summary>
/// The operations a service credential may be granted on the central service's key store (#2852). Access is denied by
/// default: a caller may run an operation only when its token carries the operation's grant. A service is enrolled with
/// <see cref="Default"/> (read and create) unless destroy or describe is asked for explicitly.
/// </summary>
/// <docs>fundamentals/security/central-service#grants</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralGrantsTests.cs</tests>
public static class CentralGrants {
  /// <summary>Reading existing keys (and the index keys hashed lookups use).</summary>
  public const string KEYS_READ = "keys:read";

  /// <summary>Creating the keys a write needs that do not exist yet.</summary>
  public const string KEYS_CREATE = "keys:create";

  /// <summary>Destroying keys: erasure. Grant it narrowly, to the service that handles erasure requests.</summary>
  public const string KEYS_DESTROY = "keys:destroy";

  /// <summary>Listing which keys exist for a selector, without their material.</summary>
  public const string KEYS_DESCRIBE = "keys:describe";

  /// <summary>Every grant there is.</summary>
  public static IReadOnlyList<string> All { get; } = [KEYS_READ, KEYS_CREATE, KEYS_DESTROY, KEYS_DESCRIBE];

  /// <summary>What a service is enrolled with when no grants are named: read and create.</summary>
  public static IReadOnlyList<string> Default { get; } = [KEYS_READ, KEYS_CREATE];

  /// <summary>Whether <paramref name="grant"/> is one of <see cref="All"/> (compared exactly).</summary>
  /// <param name="grant">A grant name.</param>
  /// <returns>Whether it is known.</returns>
  public static bool IsKnown(string? grant) => grant is not null && All.Contains(grant, StringComparer.Ordinal);

  /// <summary>
  /// The grants to enroll a service with: <see cref="Default"/> when none are named, otherwise exactly those named, each
  /// once, in <see cref="All"/>'s order.
  /// </summary>
  /// <param name="grants">The grants asked for, or <see langword="null"/>.</param>
  /// <returns>The grants.</returns>
  /// <exception cref="ArgumentException">A named grant is not one of <see cref="All"/>.</exception>
  public static IReadOnlyList<string> Normalize(IEnumerable<string>? grants) {
    if (grants is null) {
      return Default;
    }
    var asked = grants.ToList();
    if (asked.FirstOrDefault(static g => !IsKnown(g)) is { } unknown) {
      throw new ArgumentException(
        $"'{unknown}' is not a central-service grant; the grants are {string.Join(", ", All)}.", nameof(grants));
    }
    return [.. All.Where(asked.Contains)];
  }
}
