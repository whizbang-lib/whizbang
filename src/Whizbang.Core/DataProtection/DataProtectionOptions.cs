// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.DataProtection;

/// <summary>Service-wide settings of subject-scoped data protection, bound from <c>Whizbang:DataProtection</c>.</summary>
/// <docs>fundamentals/security/subject-data-protection#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
public sealed class DataProtectionOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection";

  /// <summary>
  /// How a protected member of a perspective model that names no <see cref="ProtectedAttribute.Storage"/> is stored
  /// (<c>Whizbang:DataProtection:DefaultProjectionStorage</c>, <c>Ciphertext</c> or <c>Plaintext</c>; default
  /// <see cref="ProtectedStorage.Ciphertext"/>). Changing it on a running service is safe: readers accept both stored forms,
  /// new writes take the new one, and a rebuild converts the rows already written.
  /// </summary>
  public ProtectedStorage DefaultProjectionStorage { get; set; } = ProtectedStorage.Ciphertext;

  /// <summary>The settings <paramref name="configuration"/> holds, or the defaults for each one it does not.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/> for the defaults.</param>
  /// <returns>The settings.</returns>
  /// <exception cref="InvalidOperationException">A value names no storage.</exception>
  internal static DataProtectionOptions Read(IConfiguration? configuration) {
    var options = new DataProtectionOptions();
    if (configuration?[DEFAULT_PROJECTION_STORAGE_KEY] is not { } configured) {
      return options;
    }
    options.DefaultProjectionStorage = Enum.TryParse<ProtectedStorage>(configured, ignoreCase: true, out var storage)
      && storage != ProtectedStorage.ServiceDefault && Enum.IsDefined(storage)
      ? storage
      : throw new InvalidOperationException(
        $"{DEFAULT_PROJECTION_STORAGE_KEY} is '{configured}', which names no projection storage: set it to "
        + $"'{nameof(ProtectedStorage.Ciphertext)}' or '{nameof(ProtectedStorage.Plaintext)}'.");
    return options;
  }

  private const string DEFAULT_PROJECTION_STORAGE_KEY = SECTION + ":" + nameof(DefaultProjectionStorage);
}
