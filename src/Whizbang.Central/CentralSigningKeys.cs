// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// that meets a key id it has not loaded reloads. No caller ever holds a private key (#3361): <see cref="SignAsync"/> signs,
/// so a rotation can destroy the retired key at once without failing a signature under way.
/// </summary>
internal sealed class CentralSigningKeys(ICentralDirectory directory, IMessageBodyKeyWrapper wrapper, WhizbangCentralOptions options,
    TimeProvider timeProvider) : IDisposable {
  private const string WRAP_CONTEXT = "whizbang-central-signing-key";
  private readonly SemaphoreSlim _gate = new(1, 1);
  private IReadOnlyList<SigningKeyRecord> _keys = [];
  private SigningKey? _current;

  /// <summary>
  /// A token with the claims <paramref name="writeClaims"/> writes, signed with the key that signs now and naming it. When a
  /// rotation retires that key before it signed, the token is made again with its successor, so
  /// <paramref name="writeClaims"/> may run more than once.
  /// </summary>
  internal async ValueTask<string> SignAsync(Action<Utf8JsonWriter> writeClaims, CancellationToken cancellationToken) {
    while (true) {
      var key = await _currentAsync(cancellationToken).ConfigureAwait(false);
      if (key.TrySign(writeClaims) is { } token) {
        return token;
      }
    }
  }

  // The key to sign with now, creating one when none is younger than the rotation period.
  private async ValueTask<SigningKey> _currentAsync(CancellationToken cancellationToken) {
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
      var retired = _current;
      if (retired?.KeyId == signing.KeyId) {
        return retired;
      }
      var material = await wrapper.UnwrapAsync(signing.WrappedPrivateKey, signing.KekId, AssociatedData(signing.KeyId), cancellationToken)
        .ConfigureAwait(false);
      var loaded = new SigningKey(signing.KeyId, material.Span);
      // Replaced before it is retired: a signature that finds its key retired must find the next one here.
      _current = loaded;
      retired?.Dispose();
      return loaded;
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
    var last = _current;
    // Cleared first, so a signature that finds its key retired meets the disposed gate rather than the same key again.
    _current = null;
    _gate.Dispose();
    last?.Dispose();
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

  // One private key and its id, which can only be read together. Signing and destroying the key exclude each other, and so
  // do two signatures: ECDsa does not promise that one instance can sign for two threads on any platform.
  private sealed class SigningKey : IDisposable {
    private readonly Lock _signing = new();
    private readonly ECDsa _key = ECDsa.Create();
    private bool _retired;

    internal SigningKey(string keyId, ReadOnlySpan<byte> privateKey) {
      KeyId = keyId;
      _key.ImportPkcs8PrivateKey(privateKey, out _);
    }

    internal string KeyId { get; }

    // A token signed with this key, or null when the key was retired first.
    internal string? TrySign(Action<Utf8JsonWriter> writeClaims) {
      var signingInput = CompactJwt.Es256SigningInput(KeyId, writeClaims);
      lock (_signing) {
        return _retired ? null : CompactJwt.SignEs256(_key, signingInput);
      }
    }

    public void Dispose() {
      lock (_signing) {
        _retired = true;
        _key.Dispose();
      }
    }
  }
}
