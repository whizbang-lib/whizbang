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
}
