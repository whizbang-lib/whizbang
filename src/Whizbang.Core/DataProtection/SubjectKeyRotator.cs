// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.DataProtection;

/// <summary>RED stub (#3089).</summary>
/// <docs>fundamentals/security/subject-data-protection#key-rotation</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
public sealed class SubjectKeyRotator(
    ISubjectKeyStore store, IFieldCipher cipher, TimeSpan maxAge, ISubjectKeyReencryptionStore? documents,
    IServiceScopeFactory scopeFactory, SubjectDataProtectionMetrics metrics, TimeProvider? timeProvider = null) : ISubjectKeyRotator {
  /// <summary>RED stub.</summary>
  public Microsoft.Extensions.Logging.ILogger<SubjectKeyRotator> Logger { get; init; } =
    Microsoft.Extensions.Logging.Abstractions.NullLogger<SubjectKeyRotator>.Instance;

  /// <inheritdoc />
  public ValueTask<SubjectKeyRotation> RotateAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(new SubjectKeyRotation([], dryRun || store is null || cipher is null || maxAge < TimeSpan.Zero
      || documents is null || scopeFactory is null || metrics is null || timeProvider is null));

  /// <inheritdoc />
  public ValueTask<SubjectKeyReencryption> ReencryptAsync(
      SubjectKeySelector selector, SubjectKeyReencryptionOptions? options = null, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(new SubjectKeyReencryption([], 0, 0, [], [], null, 0, options?.DryRun ?? false));
}
