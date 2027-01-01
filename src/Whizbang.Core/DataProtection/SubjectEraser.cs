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
/// <param name="metrics">Counts each erasure by level and origin, and the keys it destroyed (#3009); <see langword="null"/>
/// counts nothing.</param>
/// <docs>fundamentals/security/subject-data-protection#erasing-a-subject</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
public sealed class SubjectEraser(
    ISubjectKeyStore store, ISubjectStreamLocator? locator, ISignalBus? signals, SubjectDataProtectionMetrics? metrics = null) : ISubjectEraser {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));

  /// <summary>
  /// Told after each erasure that committed and removed keys (#3066), or <see langword="null"/> to tell no one: the central
  /// service's registration sets it, so an erasure it makes in process reaches every service at once.
  /// </summary>
  /// <docs>fundamentals/security/central-service#erasure-notifications</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectEraserTests.cs</tests>
  public ISubjectErasureAnnouncer? Announcer { get; init; }

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
    EraseManyAsync(SubjectKeySelector.ForSubject(subject), dryRun, cancellationToken);

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(
      Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    return EraseManyAsync(SubjectKeySelector.ForClass(subject, dataClass), dryRun, cancellationToken);
  }

  /// <inheritdoc />
  public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
      Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    ArgumentException.ThrowIfNullOrEmpty(purpose);
    return EraseManyAsync(SubjectKeySelector.ForPurpose(subject, dataClass, purpose), dryRun, cancellationToken);
  }

  /// <inheritdoc />
  public async ValueTask<SubjectErasureResult> EraseManyAsync(
      SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    // The dry run and the destroy ask the store the same question, so the preview is exactly the effect.
    var keys = await _store.DestroyManyAsync(selector, dryRun, cancellationToken).ConfigureAwait(false);
    if (!dryRun) {
      // A scheduled erasure and a retention sweep come through here too, so each is counted the same way, once.
      metrics?.CountErasure(selector.Level, selector.Origin, keys.Count);
    }
    IReadOnlyList<Guid> streams = locator is null || keys.Count == 0
      ? []
      : await locator.FindStreamsAsync([.. keys.Select(static k => k.Subject).Distinct()], cancellationToken).ConfigureAwait(false);
    if (!dryRun && keys.Count > 0 && signals is { IsConfigured: true } bus) {
      // Every instance of this service drops the keys and the cascade starts now, rather than at the next poll.
      var head = await _store.GetErasureSequenceAsync(cancellationToken).ConfigureAwait(false);
      await bus.PublishAsync(new SubjectErasedSignal(head.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        cancellationToken: cancellationToken).ConfigureAwait(false);
    }
    if (!dryRun && keys.Count > 0 && Announcer is { } announcer) {
      // #3066: the erasure has committed; the central service tells every service now rather than at their next poll.
      await announcer.AnnounceAsync(cancellationToken).ConfigureAwait(false);
    }
    return new SubjectErasureResult(dryRun, keys, streams);
  }
}
