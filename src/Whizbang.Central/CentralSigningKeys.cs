// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Whizbang.Central.Client;
using Whizbang.Core.Offloads;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Central;

/// <summary>
/// The central service's token signing keys (#2852): ES256 key pairs whose private halves are stored wrapped under the key
/// database's key encryption key, like every other key. One key signs for <see cref="WhizbangCentralOptions.SigningKeyRotation"/>;
/// then the next instance to sign creates a new one, and the retired key stays published until the last token it signed
/// has expired, so verification never depends on which key signed. Instances share the keys through the database: one
/// that meets a key id it has not loaded reloads.
/// </summary>
internal sealed class CentralSigningKeys(ICentralDirectory directory, IMessageBodyKeyWrapper wrapper, WhizbangCentralOptions options,
    TimeProvider timeProvider) : IDisposable {
  private const string WRAP_CONTEXT = "whizbang-central-signing-key";
  private readonly SemaphoreSlim _gate = new(1, 1);
  private IReadOnlyList<SigningKeyRecord> _keys = [];
  private (string KeyId, ECDsa Key)? _current;

  /// <summary>The key to sign with now, creating one when none is younger than the rotation period.</summary>
  internal async ValueTask<(string KeyId, ECDsa Key)> CurrentAsync(CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  /// <summary>Every key a token still alive may have been signed by, as a JSON Web Key Set.</summary>
  internal async ValueTask<JwksResponse> PublishedAsync(CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  /// <summary>The published key <paramref name="keyId"/> names, reloading once when it is not loaded; <see langword="null"/> when none.</summary>
  internal async ValueTask<JwkWire?> FindAsync(string keyId, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  public void Dispose() {
    throw new NotImplementedException();
  }

  // The oldest a published key can be: signing for the rotation period, then verifying for a token's life and the skew.
  private async ValueTask _reloadAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
    _keys = await directory.SigningKeysAsync(now - options.SigningKeyRotation - options.AccessTokenLifetime - options.ClockSkew,
      cancellationToken).ConfigureAwait(false);

  private SigningKeyRecord? _newest() => _keys.Count == 0 ? null : _keys.MaxBy(static k => k.CreatedAt);

  private bool _due(SigningKeyRecord key, DateTimeOffset now) => now >= key.CreatedAt + options.SigningKeyRotation;

  private async ValueTask<SigningKeyRecord> _createAsync(DateTimeOffset now, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static JwkWire _jwk(SigningKeyRecord record) {
    throw new NotImplementedException();
  }

  private static byte[] _associatedData(string keyId) => Encoding.UTF8.GetBytes($"{WRAP_CONTEXT}|{keyId}");
}
