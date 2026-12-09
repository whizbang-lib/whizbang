// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Signals;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The built-in <see cref="ISubjectEraser"/>: destroys the keys through the service's key store (which appends the
/// erasure to its feed in the same transaction and drops the keys from this instance's cache), finds this service's
/// streams that hold the erased subjects' data, and rings the service's other instances over the signal bus so they drop
/// the keys at once. The cascade itself is the follower's: it runs in every service, this one included, from the feed.
/// </summary>
/// <param name="store">The service's key store.</param>
/// <param name="locator">Finds this service's streams for the preview and the record, or <see langword="null"/>.</param>
/// <param name="signals">The service's signal bus, or <see langword="null"/>.</param>
/// <docs>fundamentals/security/subject-data-protection#erasing-a-subject</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
public sealed class SubjectEraser(ISubjectKeyStore store, ISubjectStreamLocator? locator, ISignalBus? signals) : ISubjectEraser {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(
      Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
      Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException($"{_store}{locator}{signals}");
}
