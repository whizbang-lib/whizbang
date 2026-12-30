// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Whizbang.Central.Client;
using Whizbang.Core.Offloads;
using Whizbang.Core.Security;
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
    var now = timeProvider.GetUtcNow();
    if (_current is { } current && _newest() is { } newest && newest.KeyId == current.KeyId && !_due(newest, now)) {
      return current;
    }
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      await _reloadAsync(now, cancellationToken).ConfigureAwait(false);
      if (_newest() is not { } signing || _due(signing, now)) {
        await directory.AddSigningKeyIfDueAsync(await _createAsync(now, cancellationToken).ConfigureAwait(false),
          now - options.SigningKeyRotation, cancellationToken).ConfigureAwait(false);
        await _reloadAsync(now, cancellationToken).ConfigureAwait(false);
        signing = _newest()!;
      }
      if (_current?.KeyId != signing.KeyId) {
        var material = await wrapper.UnwrapAsync(signing.WrappedPrivateKey, signing.KekId, AssociatedData(signing.KeyId), cancellationToken)
          .ConfigureAwait(false);
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(material.Span, out _);
        _current?.Key.Dispose();
        _current = (signing.KeyId, key);
      }
      return _current.Value;
    } finally {
      _gate.Release();
    }
  }

  /// <summary>Every key a token still alive may have been signed by, as a JSON Web Key Set.</summary>
  internal async ValueTask<JwksResponse> PublishedAsync(CancellationToken cancellationToken) {
    var now = timeProvider.GetUtcNow();
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      await _reloadAsync(now, cancellationToken).ConfigureAwait(false);
      return new JwksResponse([.. _keys.Select(static k => _jwk(k))]);
    } finally {
      _gate.Release();
    }
  }

  /// <summary>The published key <paramref name="keyId"/> names, reloading once when it is not loaded; <see langword="null"/> when none.</summary>
  internal async ValueTask<JwkWire?> FindAsync(string keyId, CancellationToken cancellationToken) {
    if (_keys.FirstOrDefault(k => k.KeyId == keyId) is { } loaded) {
      return _jwk(loaded);
    }
    var keys = await PublishedAsync(cancellationToken).ConfigureAwait(false);
    return keys.Keys.FirstOrDefault(k => k.Kid == keyId);
  }

  public void Dispose() {
    _current?.Key.Dispose();
    _gate.Dispose();
  }

  // The oldest a published key can be: signing for the rotation period, then verifying for a token's life and the skew.
  private async ValueTask _reloadAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
    _keys = await directory.SigningKeysAsync(now - options.SigningKeyRotation - options.AccessTokenLifetime - options.ClockSkew,
      cancellationToken).ConfigureAwait(false);

  private SigningKeyRecord? _newest() => _keys.Count == 0 ? null : _keys.MaxBy(static k => k.CreatedAt);

  private bool _due(SigningKeyRecord key, DateTimeOffset now) => now >= key.CreatedAt + options.SigningKeyRotation;

  private async ValueTask<SigningKeyRecord> _createAsync(DateTimeOffset now, CancellationToken cancellationToken) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var keyId = ((Guid)TrackedGuid.New()).ToString("N");
    var privateKey = key.ExportPkcs8PrivateKey();
    try {
      var wrapped = await wrapper.WrapAsync(privateKey, AssociatedData(keyId), cancellationToken).ConfigureAwait(false);
      return new SigningKeyRecord(keyId, wrapped.ToArray(), wrapper.KeyId, key.ExportSubjectPublicKeyInfo(), now);
    } finally {
      CryptographicOperations.ZeroMemory(privateKey);
    }
  }

  private static JwkWire _jwk(SigningKeyRecord record) {
    using var key = ECDsa.Create();
    key.ImportSubjectPublicKeyInfo(record.PublicKey, out _);
    return CompactJwt.PublicJwk(key, record.KeyId);
  }

  /// <summary>What a signing key's wrap binds: its key id, so a wrapped key moved to another id does not unwrap.</summary>
  internal static byte[] AssociatedData(string keyId) => Encoding.UTF8.GetBytes($"{WRAP_CONTEXT}|{keyId}");
}
