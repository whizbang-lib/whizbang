// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The in-process cache of unwrapped subject keys over <see cref="ISubjectKeyStore"/>: one store round-trip per key per
/// idle period, with leases that pin the keys a unit of work uses.
/// </summary>
/// <remarks>
/// <para>
/// Expiry slides: a hit re-fetches nothing and restarts the key's idle timer, which starts once the last lease holding the
/// key is released (<see cref="SubjectKeyCacheOptions.Ttl"/>). A key held by a lease is never evicted for idleness, so a
/// key in use stays resident as an invariant, not a timing assumption. Leases are reference-counted across concurrent
/// holders.
/// </para>
/// <para>
/// Erasure overrides every hold: <see cref="Revoke"/> drops a key at once, and a lease looking it up afterwards finds
/// nothing, so a value read after the revocation is redacted rather than decrypted.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public interface ISubjectKeyCache {
  /// <summary>Warms and holds the keys a read needs. A key that does not exist (never created, or destroyed) is absent.</summary>
  /// <param name="refs">The keys to hold.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease; dispose it when the unit of work ends.</returns>
  ValueTask<IKeyLease> AcquireAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default);

  /// <summary>Warms and holds the keys a write needs, creating each one that does not exist yet.</summary>
  /// <param name="refs">The keys to hold.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The lease; dispose it when the unit of work ends.</returns>
  ValueTask<IKeyLease> AcquireOrCreateAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default);

  /// <summary>Drops the keys at once, whatever holds them: the local half of an erasure.</summary>
  /// <param name="refs">The keys destroyed.</param>
  void Revoke(IReadOnlyCollection<SubjectKeyRef> refs);
}

/// <summary>
/// A hold on a set of subject keys for one unit of work. Disposing it releases the hold; the keys' idle timers then start.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public interface IKeyLease : IAsyncDisposable, IDisposable {
  /// <summary>The held key for <paramref name="key"/>, or <see langword="null"/> when it does not exist or was revoked.</summary>
  /// <param name="key">The key reference.</param>
  SubjectKey? this[SubjectKeyRef key] { get; }

  /// <summary>The held key whose id is <paramref name="dekId"/>, or <see langword="null"/>: how a read finds the key an envelope names.</summary>
  /// <param name="dekId">The key id.</param>
  /// <returns>The key, or <see langword="null"/>.</returns>
  SubjectKey? FindByDekId(Guid dekId);
}

/// <summary>Settings of the subject key cache, bound from <c>Whizbang:DataProtection:KeyCache</c>.</summary>
/// <docs>fundamentals/security/subject-data-protection#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public sealed class SubjectKeyCacheOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection:KeyCache";

  /// <summary>
  /// How long a key stays cached once no lease holds it, restarted by every hit (<c>Whizbang:DataProtection:KeyCache:Ttl</c>,
  /// default 5 minutes). It bounds how long a key destroyed by another process stays usable here; it is not the erasure
  /// mechanism.
  /// </summary>
  public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(5);
}
