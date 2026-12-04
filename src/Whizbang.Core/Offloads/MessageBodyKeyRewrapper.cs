// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Core.Offloads;

/// <summary>
/// Re-wraps the data keys of a store's sealed bodies under the cipher's current key (#2792), without touching any body's
/// ciphertext, so retired keys can be dropped from the keyring. Runs behind <c>RewrapOffloadedBodyKeysCommand</c>.
/// </summary>
/// <remarks>
/// <para>
/// It walks the descriptors the store keeps beside its bodies (<see cref="IMessageBodyStore.ListStoredBodiesAsync"/>)
/// and, for each body this cipher sealed in descriptor format 2 under a key that is not current, unwraps the data key
/// under the old key and wraps it again under the current one, then replaces the stored descriptor if the body has not
/// changed since it was listed. Receivers prefer the stored descriptor over the claim's, so a re-wrapped body opens once
/// the old key is gone.
/// </para>
/// <para>
/// What it cannot move it reports rather than hides: format 1 bodies (their tag binds the key id), bodies whose key the
/// keyring no longer holds, bodies with no stored descriptor (unsealed, or uploaded before stored descriptors existed),
/// and bodies another re-wrap changed first. <see cref="MessageBodyRewrapReport.RetiredKeysStillReferenced"/> names
/// every key a stored body still needs.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/StoredCipherDescriptorTests.cs</tests>
public static class MessageBodyKeyRewrapper {
  /// <summary>Re-wraps every format 2 body <paramref name="cipher"/> sealed in <paramref name="store"/>.</summary>
  /// <param name="store">The body store to walk.</param>
  /// <param name="cipher">The cipher whose bodies to re-wrap; only <see cref="AesGcmEnvelopeCipher"/> can.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was moved, what was not and why, and which retired keys are still referenced.</returns>
  public static async Task<MessageBodyRewrapReport> RewrapAsync(IMessageBodyStore store, IMessageBodyCipher cipher, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(cipher);
    var rewrapping = cipher as AesGcmEnvelopeCipher;
    var tally = new Tally();
    if (!store.StoresCipherDescriptors || rewrapping is null) {
      return tally.Report(store, cipher, store.StoresCipherDescriptors, rewrapping is not null);
    }

    await foreach (var body in store.ListStoredBodiesAsync(cancellationToken).ConfigureAwait(false)) {
      await _rewrapOneAsync(store, rewrapping, body, tally, cancellationToken).ConfigureAwait(false);
    }
    return tally.Report(store, cipher, storeSupported: true, cipherSupported: true);
  }

  private static async Task _rewrapOneAsync(IMessageBodyStore store, AesGcmEnvelopeCipher cipher, StoredMessageBody body, Tally tally, CancellationToken cancellationToken) {
    if (body.Cipher is not { } descriptor) {
      tally.NoStoredDescriptor++;
      return;
    }
    if (!string.Equals(descriptor.CipherName, cipher.CipherName, StringComparison.Ordinal)) {
      tally.OtherCipher++;
      return;
    }
    if (descriptor.FormatVersion == MessageBodyCipherDescriptor.FORMAT_VERSION_1) {
      tally.Format1Skipped++;
      tally.Reference(descriptor.KeyId);
      return;
    }
    MessageBodyCipherDescriptor rewrapped;
    try {
      rewrapped = await cipher.RewrapAsync(descriptor, cancellationToken).ConfigureAwait(false);
    } catch (CryptographicException ex) {
      tally.Reference(descriptor.KeyId);
      tally.Failures.Add(new MessageBodyRewrapFailure(body.StorageKey, descriptor.KeyId, ex.Message));
      return;
    }
    if (ReferenceEquals(rewrapped, descriptor)) {
      tally.AlreadyCurrent++;
    } else if (await store.ReplaceCipherDescriptorAsync(body, rewrapped, cancellationToken).ConfigureAwait(false)) {
      tally.Rewrapped++;
    } else {
      tally.Conflicts++;
    }
  }

  private sealed class Tally {
    public int Rewrapped;
    public int AlreadyCurrent;
    public int Format1Skipped;
    public int OtherCipher;
    public int NoStoredDescriptor;
    public int Conflicts;
    public List<MessageBodyRewrapFailure> Failures { get; } = [];
    private readonly Dictionary<string, int> _referenced = new(StringComparer.Ordinal);

    public void Reference(string keyId) => _referenced[keyId] = _referenced.GetValueOrDefault(keyId) + 1;

    public MessageBodyRewrapReport Report(IMessageBodyStore store, IMessageBodyCipher cipher, bool storeSupported, bool cipherSupported) =>
      new(store.ProviderName, cipher.CipherName, storeSupported, cipherSupported,
        Rewrapped, AlreadyCurrent, Format1Skipped, Failures.Count, OtherCipher, NoStoredDescriptor, Conflicts,
        _referenced, Failures);
  }
}

/// <summary>What a re-wrap of one store's bodies under one cipher did.</summary>
/// <param name="ProviderName">The body store walked.</param>
/// <param name="CipherName">The cipher whose bodies were re-wrapped.</param>
/// <param name="StoreSupported">False when the store keeps no descriptors beside its bodies; nothing was walked.</param>
/// <param name="CipherSupported">False when the cipher cannot re-wrap; nothing was walked.</param>
/// <param name="Rewrapped">Bodies moved to the current key.</param>
/// <param name="AlreadyCurrent">Bodies already under the current key.</param>
/// <param name="Format1Skipped">Format 1 bodies, which cannot be re-wrapped; their keys stay referenced until they expire.</param>
/// <param name="Failed">Bodies whose data key could not be unwrapped (the key is gone, or the descriptor was altered); see <paramref name="Failures"/>.</param>
/// <param name="OtherCipher">Bodies another cipher sealed.</param>
/// <param name="NoStoredDescriptor">Bodies with no stored descriptor: unsealed, or uploaded before stored descriptors existed.</param>
/// <param name="Conflicts">Bodies changed since they were listed (another re-wrap got there first); run again to settle them.</param>
/// <param name="RetiredKeysStillReferenced">Each key a stored body still needs that this run could not move it off, with how many bodies need it. A retired key not named here, and not needed by format 1 bodies sealed before stored descriptors existed, can be dropped.</param>
/// <param name="Failures">One entry per failed body: its storage key, its key id and why.</param>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public sealed record MessageBodyRewrapReport(
  string ProviderName,
  string CipherName,
  bool StoreSupported,
  bool CipherSupported,
  int Rewrapped,
  int AlreadyCurrent,
  int Format1Skipped,
  int Failed,
  int OtherCipher,
  int NoStoredDescriptor,
  int Conflicts,
  IReadOnlyDictionary<string, int> RetiredKeysStillReferenced,
  IReadOnlyList<MessageBodyRewrapFailure> Failures);

/// <summary>A body a re-wrap could not move.</summary>
/// <param name="StorageKey">The body's storage key.</param>
/// <param name="KeyId">The key its descriptor names.</param>
/// <param name="Reason">Why the data key could not be re-wrapped.</param>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public sealed record MessageBodyRewrapFailure(string StorageKey, string KeyId, string Reason);
