// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.DataProtection;

/// <summary>The built-in <see cref="ISubjectKeyCache"/>.</summary>
/// <param name="store">The key store misses are fetched from, in one bulk call per acquire.</param>
/// <param name="options">The cache settings.</param>
/// <param name="timeProvider">The clock idle expiry is measured on.</param>
/// <docs>fundamentals/security/subject-data-protection#the-key-cache</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public sealed class SubjectKeyCache(ISubjectKeyStore store, IOptions<SubjectKeyCacheOptions> options, TimeProvider timeProvider)
  : ISubjectKeyCache {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));
  private readonly TimeSpan _ttl = (options ?? throw new ArgumentNullException(nameof(options))).Value.Ttl;
  private readonly TimeProvider _clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

  /// <summary>How many keys are resident.</summary>
  public int Count => throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IKeyLease> AcquireAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IKeyLease> AcquireOrCreateAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public void Revoke(IReadOnlyCollection<SubjectKeyRef> refs) => throw new NotImplementedException();
}
