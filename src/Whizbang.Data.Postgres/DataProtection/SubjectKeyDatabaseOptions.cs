// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Configuration;
using Whizbang.Core.Offloads;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Settings of the separate-database subject key store, bound from <c>Whizbang:DataProtection:KeyDatabase</c>
/// (environment form <c>Whizbang__DataProtection__KeyDatabase__ConnectionString</c> and so on). Code set in the
/// registration's callback wins over configuration.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyDatabaseRegistrationTests.cs</tests>
public sealed class SubjectKeyDatabaseOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection:KeyDatabase";

  /// <summary>
  /// The connection string of the key database (<c>Whizbang:DataProtection:KeyDatabase:ConnectionString</c>). Required. It
  /// must not reach the database that holds the service's event store or perspectives: the store refuses to start when it
  /// does.
  /// </summary>
  public SensitiveString? ConnectionString { get; set; }

  /// <summary>The schema <c>wh_subjects</c> lives in (<c>Whizbang:DataProtection:KeyDatabase:Schema</c>, default <c>public</c>).</summary>
  public string Schema { get; set; } = "public";

  /// <summary>
  /// The key encryption key every data key is wrapped under, as 32 bytes in base64
  /// (<c>Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey</c>), from a secret store, never from source. Used when no
  /// <see cref="KeyWrapper"/> is set.
  /// </summary>
  public SensitiveString? KeyEncryptionKey { get; set; }

  /// <summary>
  /// The id recorded with every key wrapped under <see cref="KeyEncryptionKey"/>
  /// (<c>Whizbang:DataProtection:KeyDatabase:KeyEncryptionKeyId</c>, default <c>subject-keys-1</c>).
  /// </summary>
  public string KeyEncryptionKeyId { get; set; } = "subject-keys-1";

  /// <summary>
  /// The wrapper of data keys, for a key encryption key held in a vault or key service; takes precedence over
  /// <see cref="KeyEncryptionKey"/>.
  /// </summary>
  public IMessageBodyKeyWrapper? KeyWrapper { get; set; }

  /// <summary>
  /// Key encryption keys no longer current that keys may still be wrapped under
  /// (<c>Whizbang:DataProtection:KeyDatabase:RetiredKeyEncryptionKeys:{n}:Id</c> and <c>:Key</c>, #3089): read, never
  /// wrapped under, until the re-wrap has moved every key under <see cref="KeyEncryptionKey"/>. A key encryption key is
  /// rotated by configuring a new one with a new <see cref="KeyEncryptionKeyId"/> and keeping the old one here; the store
  /// refuses to start while a key is under a key encryption key that is neither, so one is never retired too early.
  /// Ignored when a <see cref="KeyWrapper"/> is set, which then holds its own retired keys.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresKeyEncryptionKeyRotationTests.cs</tests>
  public IList<RetiredKeyEncryptionKey> RetiredKeyEncryptionKeys { get; } = [];

  /// <summary>
  /// Whether the key database stores a keyed hash of each subject id instead of the id
  /// (<c>Whizbang:DataProtection:KeyDatabase:PseudonymizeSubjects</c>, default <see langword="false"/>, #3065). On, a row's
  /// identity is <c>HMAC-SHA256(pepper, subject)</c> and the subject id is kept only sealed under a key derived from the
  /// pepper, in the keys, the erasure feed and the central service's destroy audit, so a copy of the key database alone
  /// does not say whose keys it holds. Data classes and purposes stay readable. The pepper comes from
  /// <see cref="SubjectPepper"/>, <see cref="PepperSource"/>, or, behind the central service, its vault. Turning it on for a
  /// database that already holds keys converts them with the backend migration.
  /// </summary>
  public bool PseudonymizeSubjects { get; set; }

  /// <summary>
  /// The pepper subject ids are hashed and sealed with, as at least 32 bytes in base64
  /// (<c>Whizbang:DataProtection:KeyDatabase:SubjectPepper</c>), from a secret store, never from source and never in the key
  /// database. Read beside the key database's own key encryption key; a configured pepper wins over a vault's.
  /// </summary>
  public SensitiveString? SubjectPepper { get; set; }

  /// <summary>
  /// The id recorded with every identity hashed under <see cref="SubjectPepper"/>
  /// (<c>Whizbang:DataProtection:KeyDatabase:SubjectPepperId</c>, default <c>subject-pepper-1</c>). A new id with a new
  /// pepper, the old one kept in <see cref="RetiredSubjectPeppers"/>, is a pepper rotation.
  /// </summary>
  public string SubjectPepperId { get; set; } = "subject-pepper-1";

  /// <summary>
  /// Peppers no longer current that rows may still be hashed under
  /// (<c>Whizbang:DataProtection:KeyDatabase:RetiredSubjectPeppers:{n}:Id</c> and <c>:Pepper</c>): read until the
  /// migration has re-hashed every row under the current one.
  /// </summary>
  public IList<RetiredSubjectPepper> RetiredSubjectPeppers { get; } = [];

  /// <summary>Where the pepper comes from when not from <see cref="SubjectPepper"/>: a vault or a secret service, set in code.</summary>
  public ISubjectPepperSource? PepperSource { get; set; }

  /// <summary>
  /// The wrapper keys are wrapped and read under (#3089): <see cref="KeyWrapper"/> when set; otherwise
  /// <see cref="KeyEncryptionKey"/>, with every one of <see cref="RetiredKeyEncryptionKeys"/> still read; or
  /// <see langword="null"/> when no key encryption key is configured.
  /// </summary>
  /// <exception cref="InvalidOperationException">A retired key encryption key has no key.</exception>
  internal IMessageBodyKeyWrapper? CreateKeyWrapper() {
    if (KeyWrapper is not null || string.IsNullOrWhiteSpace(KeyEncryptionKey?.Reveal())) {
      return KeyWrapper;
    }
    var current = Convert.FromBase64String(KeyEncryptionKey.Reveal());
    if (RetiredKeyEncryptionKeys.Count == 0) {
      return new LocalAesKeyWrapper(KeyEncryptionKeyId, current);
    }
    return new RotatingAesKeyWrapper(new AesKeyEncryptionKey(KeyEncryptionKeyId, current), RetiredKeyEncryptionKeys.Select(static retired =>
      new AesKeyEncryptionKey(retired.Id, Convert.FromBase64String(string.IsNullOrWhiteSpace(retired.Key?.Reveal())
        ? throw new InvalidOperationException(
          $"The retired key encryption key '{retired.Id}' ({SECTION}:RetiredKeyEncryptionKeys) has no key: keep it configured with its "
          + "32 bytes in base64 until the re-wrap reports no key under it.")
        : retired.Key.Reveal()))).ToList());
  }
}

/// <summary>A pepper rows may still be hashed under, kept readable until a rotation's migration completes (#3065).</summary>
/// <docs>fundamentals/security/subject-data-protection#pseudonymized-subject-ids</docs>
/// <tests>tests/Whizbang.Central.Tests/SubjectIdentityTests.cs</tests>
public sealed class RetiredSubjectPepper {
  /// <summary>The pepper's id, as rows record it.</summary>
  public string Id { get; set; } = string.Empty;

  /// <summary>The pepper, at least 32 bytes in base64.</summary>
  public SensitiveString? Pepper { get; set; }
}

/// <summary>A key encryption key keys may still be wrapped under, kept readable until a rotation's re-wrap completes (#3089).</summary>
/// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresKeyEncryptionKeyRotationTests.cs</tests>
public sealed class RetiredKeyEncryptionKey {
  /// <summary>The key encryption key's id, as the keys wrapped under it record it.</summary>
  public string Id { get; set; } = string.Empty;

  /// <summary>The key encryption key, 32 bytes in base64, from a secret store.</summary>
  public SensitiveString? Key { get; set; }
}
