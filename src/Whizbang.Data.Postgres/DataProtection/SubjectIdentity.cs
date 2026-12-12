// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Where the key database's subject pepper comes from (#3065): configuration
/// (<c>Whizbang:DataProtection:KeyDatabase:SubjectPepper</c>), or, behind the central service, its vault. The pepper never
/// lives in the key database, so a copy of it alone cannot map a hashed identity back to a subject.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#pseudonymized-subject-ids</docs>
/// <tests>tests/Whizbang.Central.Tests/SubjectIdentityTests.cs</tests>
public interface ISubjectPepperSource {
  /// <summary>The id of the pepper new identities are hashed under, recorded with every row it hashes.</summary>
  string CurrentId { get; }

  /// <summary>Every pepper id rows may be hashed under: the current one first, then the retired ones.</summary>
  IReadOnlyList<string> Ids { get; }

  /// <summary>The pepper <paramref name="pepperId"/> names (at least 32 bytes).</summary>
  /// <param name="pepperId">One of <see cref="Ids"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pepper.</returns>
  /// <exception cref="CryptographicException">The id names no pepper this source holds.</exception>
  ValueTask<ReadOnlyMemory<byte>> GetAsync(string pepperId, CancellationToken cancellationToken);
}

/// <summary>The pepper and the retired peppers configured on <see cref="SubjectKeyDatabaseOptions"/>.</summary>
internal sealed class ConfiguredSubjectPepperSource : ISubjectPepperSource {
  private readonly Dictionary<string, byte[]> _peppers = new(StringComparer.Ordinal);

  internal ConfiguredSubjectPepperSource(SubjectKeyDatabaseOptions options) {
    CurrentId = options.SubjectPepperId;
    _peppers[CurrentId] = Convert.FromBase64String(options.SubjectPepper!.Reveal());
    foreach (var retired in options.RetiredSubjectPeppers) {
      _peppers[retired.Id] = Convert.FromBase64String(retired.Pepper!.Reveal());
    }
    Ids = [.. _peppers.Keys];
  }

  public string CurrentId { get; }

  public IReadOnlyList<string> Ids { get; }

  public ValueTask<ReadOnlyMemory<byte>> GetAsync(string pepperId, CancellationToken cancellationToken) =>
    _peppers.TryGetValue(pepperId, out var pepper)
      ? ValueTask.FromResult<ReadOnlyMemory<byte>>(pepper)
      : throw new CryptographicException($"No subject pepper '{pepperId}' is configured: keep it in RetiredSubjectPeppers until the migration has re-hashed its rows.");
}

/// <summary>
/// How a subject id is stored in the key database (#3065): as itself, or as a keyed hash with the id sealed beside it.
/// </summary>
/// <remarks>
/// The hash is the first 128 bits of HMAC-SHA256 over the id, under a key derived from the pepper (HKDF, its own label), so
/// it fits the column a subject id has always had and every lookup keeps its index; a collision needs 2^64 subjects. The
/// sealed id is AES-256-GCM under a second key derived from the pepper, with a random nonce, so two rows of one subject
/// seal differently and the sealed ids do not show how many subjects there are. It is written as the pepper id's length
/// and text, the nonce, the ciphertext and the tag, so the pepper that opens it is named by the value itself.
/// </remarks>
internal sealed class SubjectIdentity {
  private const int MIN_PEPPER_BYTES = 32;
  private const int NONCE_BYTES = 12;
  private const int TAG_BYTES = 16;
  private const int SUBJECT_BYTES = 16;
  private readonly Dictionary<string, (byte[] Hash, byte[] Seal)> _keys;
  private readonly List<string> _ids;

  private SubjectIdentity(Dictionary<string, (byte[] Hash, byte[] Seal)> keys, List<string> ids, string? pepperId) {
    _keys = keys;
    _ids = ids;
    PepperId = pepperId;
  }

  /// <summary>Subject ids stored as themselves: no pepper configured.</summary>
  internal static SubjectIdentity Plain { get; } = new([], [], null);

  /// <summary>Loads every pepper <paramref name="source"/> holds; new rows are hashed when <paramref name="pseudonymize"/>.</summary>
  internal static async ValueTask<SubjectIdentity> LoadAsync(ISubjectPepperSource source, bool pseudonymize, CancellationToken cancellationToken) {
    Dictionary<string, (byte[] Hash, byte[] Seal)> keys = new(StringComparer.Ordinal);
    foreach (var id in source.Ids) {
      var pepper = await source.GetAsync(id, cancellationToken).ConfigureAwait(false);
      if (pepper.Length < MIN_PEPPER_BYTES) {
        throw new InvalidOperationException(
          $"The subject pepper '{id}' is {pepper.Length} bytes; it must be at least 32 bytes (base64 in {SubjectKeyDatabaseOptions.SECTION}:SubjectPepper).");
      }
      var bytes = pepper.ToArray();
      keys[id] = (_derive(bytes, id, "hash"), _derive(bytes, id, "seal"));
      CryptographicOperations.ZeroMemory(bytes);
    }
    return new SubjectIdentity(keys, [.. source.Ids], pseudonymize ? source.CurrentId : null);
  }

  /// <summary>The pepper new rows are hashed under; <see langword="null"/> when they are stored as themselves.</summary>
  internal string? PepperId { get; }

  /// <summary>The identity a new row of <paramref name="subject"/> is stored under.</summary>
  internal Guid Store(Guid subject) => PepperId is null ? subject : _hash(subject, PepperId);

  /// <summary>The subject id sealed for storing beside its hash; <see langword="null"/> when rows are stored as themselves.</summary>
  internal byte[]? Seal(Guid subject) {
    if (PepperId is null) {
      return null;
    }
    var id = Encoding.UTF8.GetBytes(PepperId);
    var sealedSubject = new byte[1 + id.Length + NONCE_BYTES + SUBJECT_BYTES + TAG_BYTES];
    sealedSubject[0] = (byte)id.Length;
    id.CopyTo(sealedSubject, 1);
    var nonce = sealedSubject.AsSpan(1 + id.Length, NONCE_BYTES);
    RandomNumberGenerator.Fill(nonce);
    using var aes = new AesGcm(_keys[PepperId].Seal, TAG_BYTES);
    aes.Encrypt(nonce, subject.ToByteArray(bigEndian: true), sealedSubject.AsSpan(1 + id.Length + NONCE_BYTES, SUBJECT_BYTES),
      sealedSubject.AsSpan(1 + id.Length + NONCE_BYTES + SUBJECT_BYTES), id);
    return sealedSubject;
  }

  /// <summary>Every identity a row of <paramref name="subject"/> may be stored under: itself, and its hash under each pepper.</summary>
  internal IReadOnlyList<Guid> Candidates(Guid subject) => [subject, .. _ids.Select(id => _hash(subject, id))];

  /// <summary>The subject id a stored identity stands for: the sealed id when there is one, else the identity itself.</summary>
  internal Guid Reveal(Guid stored, byte[]? sealedSubject) {
    if (sealedSubject is null) {
      return stored;
    }
    var idLength = sealedSubject[0];
    var id = Encoding.UTF8.GetString(sealedSubject, 1, idLength);
    if (!_keys.TryGetValue(id, out var key)) {
      throw new CryptographicException($"A subject id is sealed under the pepper '{id}', which is not configured.");
    }
    var span = sealedSubject.AsSpan(1 + idLength);
    var subject = new byte[SUBJECT_BYTES];
    using var aes = new AesGcm(key.Seal, TAG_BYTES);
    aes.Decrypt(span[..NONCE_BYTES], span.Slice(NONCE_BYTES, SUBJECT_BYTES), span[(NONCE_BYTES + SUBJECT_BYTES)..], subject,
      sealedSubject.AsSpan(1, idLength));
    return new Guid(subject, bigEndian: true);
  }

  private Guid _hash(Guid subject, string pepperId) {
    var mac = HMACSHA256.HashData(_keys[pepperId].Hash, subject.ToByteArray(bigEndian: true));
    return new Guid(mac.AsSpan(0, SUBJECT_BYTES), bigEndian: true);
  }

  // A key of its own per use, so the hash and the seal never share one.
  private static byte[] _derive(byte[] pepper, string id, string use) =>
    HKDF.DeriveKey(HashAlgorithmName.SHA256, pepper, 32, salt: [], info: Encoding.UTF8.GetBytes($"whizbang-subject-identity|{use}|{id}"));
}
