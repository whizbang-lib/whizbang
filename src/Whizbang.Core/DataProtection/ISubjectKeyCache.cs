// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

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

  /// <summary>
  /// Holds the keys only when every one is resident, without asking the key store (#3262): what a synchronous document
  /// reader or writer asks first, so a key it then fetches is counted as a wait however fast the store answers. A cache
  /// that does not say what it holds reports nothing resident, so every synchronous read through it is counted.
  /// </summary>
  /// <param name="refs">The keys to hold.</param>
  /// <param name="lease">The lease when every key is resident; dispose it when the unit of work ends.</param>
  /// <returns><see langword="true"/> when every key was resident and is now held; otherwise nothing is held.</returns>
  /// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheDefaultsTests.cs</tests>
  bool TryAcquireResident(IReadOnlyCollection<SubjectKeyRef> refs, [NotNullWhen(true)] out IKeyLease? lease) {
    ArgumentNullException.ThrowIfNull(refs);
    lease = null;
    return false;
  }

  /// <summary>Drops the keys at once, every version of each, whatever holds them: the local half of an erasure.</summary>
  /// <param name="refs">The keys destroyed.</param>
  void Revoke(IReadOnlyCollection<SubjectKeyRef> refs);

  /// <summary>
  /// Drops the named versions at once, whatever holds them, and leaves every other version of their keys (#3089): what
  /// retiring a version does in this process. A lease looking one up afterwards finds nothing.
  /// </summary>
  /// <param name="versions">The versions retired.</param>
  /// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
  void RevokeVersions(IReadOnlyCollection<SubjectKeyVersion> versions) =>
    Revoke([.. (versions ?? throw new ArgumentNullException(nameof(versions))).Select(static v => v.Key).Distinct()]);

  /// <summary>
  /// Stops serving the keys from the cache without revoking them (#3089): every lease that holds them keeps them, and the
  /// next acquire fetches them again, so a rotation made in this process is used by the next write at once.
  /// </summary>
  /// <param name="refs">The keys rotated.</param>
  /// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
  void Forget(IReadOnlyCollection<SubjectKeyRef> refs) {
    ArgumentNullException.ThrowIfNull(refs);
  }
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

  /// <summary>
  /// The held version <paramref name="version"/> of the key whose id is <paramref name="dekId"/>, or <see langword="null"/>
  /// (#3089): how a read finds the exact key a sealed value's envelope pins, current or earlier.
  /// </summary>
  /// <param name="dekId">The key id.</param>
  /// <param name="version">The version the envelope pins.</param>
  /// <returns>The key, or <see langword="null"/> when it is not held, was revoked or retired.</returns>
  /// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
  SubjectKey? FindKey(Guid dekId, int version) => FindByDekId(dekId) is { } key && key.Version == version ? key : null;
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

  /// <summary>
  /// How long a key is served from the cache, however often it is used, before the next acquire fetches it again
  /// (<c>Whizbang:DataProtection:KeyCache:MaxAge</c>, default 15 minutes, #3089). It bounds how long a key rotated by
  /// another process goes on sealing new values here; an eager re-encryption waits this long after a rotation before it
  /// retires the earlier version. A lease keeps the keys it was given.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#configuration</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
  public TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(15);
}
