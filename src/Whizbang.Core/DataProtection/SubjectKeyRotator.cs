// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.DataProtection;

/// <summary>The built-in <see cref="ISubjectKeyRotator"/> (#3089).</summary>
/// <param name="store">The key store, as the service resolves it, so its cache follows rotations and retirements.</param>
/// <param name="cipher">The cipher values are opened and sealed with.</param>
/// <param name="maxAge">The key cache's maximum age: how long after a rotation another process may still seal under the earlier version.</param>
/// <param name="documents">Finds the streams that name a subject, and reads and replaces the documents; <see langword="null"/>
/// without a storage driver.</param>
/// <param name="scopeFactory">The scopes the perspective registry is resolved from.</param>
/// <param name="metrics">The meters a rotation and a re-encryption count on.</param>
/// <param name="timeProvider">The clock a run is dated and its retirement timed on; the system clock when <see langword="null"/>.</param>
/// <docs>fundamentals/security/subject-data-protection#key-rotation</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRotatorTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/KeyRotationTests.cs</tests>
public sealed partial class SubjectKeyRotator(
    ISubjectKeyStore store, IFieldCipher cipher, TimeSpan maxAge, ISubjectKeyReencryptionStore? documents,
    IServiceScopeFactory scopeFactory, SubjectDataProtectionMetrics metrics, TimeProvider? timeProvider = null) : ISubjectKeyRotator {
  private readonly ISubjectKeyStore _store = store ?? throw new ArgumentNullException(nameof(store));
  private readonly IFieldCipher _cipher = cipher ?? throw new ArgumentNullException(nameof(cipher));
  private readonly IServiceScopeFactory _scopes = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
  private readonly SubjectDataProtectionMetrics _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
  private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

  /// <summary>Logs each rotation and run; nothing when unset.</summary>
  public ILogger<SubjectKeyRotator> Logger { get; init; } = NullLogger<SubjectKeyRotator>.Instance;

  /// <inheritdoc />
  public async ValueTask<SubjectKeyRotation> RotateAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    var refs = await _store.DescribeAsync(selector, cancellationToken).ConfigureAwait(false);
    if (dryRun) {
      var current = await _store.GetManyAsync(refs, cancellationToken).ConfigureAwait(false);
      return new SubjectKeyRotation([.. current.Select(static pair => new SubjectKeyVersion(pair.Key, pair.Value.Version + 1))], DryRun: true);
    }
    var rotated = await _store.RotateManyAsync(refs, cancellationToken).ConfigureAwait(false);
    _metrics.CountVersionsCreated(rotated.Count);
    LogRotated(Logger, rotated.Count);
    return new SubjectKeyRotation([.. rotated.Select(static pair => new SubjectKeyVersion(pair.Key, pair.Value.Version))], DryRun: false);
  }

  /// <inheritdoc />
  public async ValueTask<SubjectKeyReencryption> ReencryptAsync(
      SubjectKeySelector selector, SubjectKeyReencryptionOptions? options = null, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(selector);
    selector.ThrowIfOpen();
    options ??= new SubjectKeyReencryptionOptions();
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchSize);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPasses);
    if (documents is null) {
      throw new InvalidOperationException(
        "Re-encrypting needs the service's database to find the documents in: register a storage driver (AddWhizbangPostgres "
        + "or the Entity Framework Core driver), which registers the re-encryption's document store.");
    }
    var startedAt = _clock.GetUtcNow();
    var run = new Run([.. await _store.DescribeAsync(selector, cancellationToken).ConfigureAwait(false)]);
    var versions = await _versionsAsync(run, cancellationToken).ConfigureAwait(false);
    // Measured before any pass: every process has stopped sealing under an earlier version once MaxAge has passed since its
    // key's rotation, so a pass that starts after it and finds nothing leaves nothing a late writer could add to.
    var latestRotation = versions.Values.Select(static v => v.Current.CreatedAt ?? DateTimeOffset.MinValue).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
    var retireAfter = latestRotation == DateTimeOffset.MinValue ? startedAt : latestRotation + maxAge;
    versions = await _passesAsync(run, versions, options, documents, cancellationToken).ConfigureAwait(false);
    DateTimeOffset? waitUntil = startedAt >= retireAfter ? null : retireAfter;
    var (retired, pending) = options.Retire && !options.DryRun && run.Remaining == 0
      ? await _retireAsync(versions, waitUntil, cancellationToken).ConfigureAwait(false)
      : ([], null);
    if (!options.DryRun) {
      await _recordAsync(run, selector, retired.Count, startedAt, documents, cancellationToken).ConfigureAwait(false);
    }
    return new SubjectKeyReencryption(run.Documents, run.Unreadable, run.Changed, [.. run.Erased], retired, pending, run.Remaining, options.DryRun);
  }

  // Passes over the documents until one finds nothing under an earlier version, or the passes run out; a dry run's one
  // pass only finds. Returns the keys as the last pass left them.
  private async ValueTask<Dictionary<Guid, Held>> _passesAsync(Run run, Dictionary<Guid, Held> versions, SubjectKeyReencryptionOptions options,
      ISubjectKeyReencryptionStore store, CancellationToken cancellationToken) {
    for (var pass = 0; pass < options.MaxPasses && versions.Count > 0; pass++) {
      var found = await _locateAsync(run, versions, store, cancellationToken).ConfigureAwait(false);
      run.Remaining = found.Count;
      if (found.Count == 0 || options.DryRun) {
        run.Documents.AddRange(found.Select(static d => d.Id));
        break;
      }
      var rewrittenBefore = run.Rewritten;
      foreach (var batch in found.Chunk(options.BatchSize)) {
        if (run.Rewritten > 0) {
          // An erasure meanwhile wins: its keys are dropped, and its subjects' documents are left for the cascade.
          versions = await _versionsAsync(run, cancellationToken).ConfigureAwait(false);
        }
        await _rewriteAsync(run, batch, versions, store, cancellationToken).ConfigureAwait(false);
      }
      // What this pass did not rewrite is left, until a later pass finds it again or finds nothing.
      run.Remaining = found.Count - (run.Rewritten - rewrittenBefore);
      versions = await _versionsAsync(run, cancellationToken).ConfigureAwait(false);
    }
    return versions;
  }

  // Retires every earlier version of the run's keys, or, while another process may still seal under one, says when it may.
  private async ValueTask<(IReadOnlyList<SubjectKeyVersion> Retired, DateTimeOffset? Pending)> _retireAsync(
      Dictionary<Guid, Held> versions, DateTimeOffset? pending, CancellationToken cancellationToken) {
    if (pending is not null) {
      return ([], pending);
    }
    var retired = await _store.RetireVersionsAsync(
      [.. versions.Values.SelectMany(static v => v.Previous.Keys.Select(version => new SubjectKeyVersion(v.Reference, version)))],
      cancellationToken: cancellationToken).ConfigureAwait(false);
    return (retired, null);
  }

  // The run's audit record, its meters and its log line: never a subject id.
  private async ValueTask _recordAsync(Run run, SubjectKeySelector selector, int retired, DateTimeOffset startedAt, ISubjectKeyReencryptionStore store,
      CancellationToken cancellationToken) {
    await store.RecordAsync(new SubjectKeyReencryptionRecord((Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(), selector.Subjects?.Count,
      selector.Classes, selector.Purposes, run.Keys.Count, _count(run, SealedDocumentKind.Event), _count(run, SealedDocumentKind.Row),
      _count(run, SealedDocumentKind.Snapshot), run.Unreadable, run.Erased.Count, retired, startedAt, _clock.GetUtcNow()), cancellationToken)
      .ConfigureAwait(false);
    foreach (var kind in Enum.GetValues<SealedDocumentKind>()) {
      _metrics.CountReencrypted(kind, _count(run, kind));
    }
    LogReencrypted(Logger, run.Documents.Count, run.Remaining, retired);
  }

  private static int _count(Run run, SealedDocumentKind kind) => run.Documents.Count(d => d.Kind == kind);

  // Every key of the run still held, with every version, by key id: a key no longer held was erased, and leaves the run.
  private async ValueTask<Dictionary<Guid, Held>> _versionsAsync(Run run, CancellationToken cancellationToken) {
    var held = await _store.GetKeyVersionsAsync(run.Keys, cancellationToken).ConfigureAwait(false);
    foreach (var gone in run.Keys.Where(k => !held.ContainsKey(k)).ToList()) {
      run.Keys.Remove(gone);
      run.Erased.Add(gone);
    }
    var byDek = new Dictionary<Guid, Held>();
    foreach (var (reference, versions) in held) {
      // A key at its only version has nothing under an earlier one.
      if (versions.Count > 1) {
        byDek[versions[^1].DekId] = new Held(reference, versions[^1], versions.Take(versions.Count - 1).ToDictionary(static k => k.Version));
      }
    }
    return byDek;
  }

  // Every document of this service that holds a value under an earlier version of a run's key: the events that name its
  // subjects, the rows of each protected read model keyed by their streams or naming them, and those rows' snapshots.
  private async ValueTask<List<SealedDocument>> _locateAsync(Run run, Dictionary<Guid, Held> versions, ISubjectKeyReencryptionStore store,
      CancellationToken cancellationToken) {
    Guid[] subjects = [.. versions.Values.Select(static v => v.Reference.Subject).Distinct()];
    var located = await store.FindStreamsAsync(subjects, cancellationToken).ConfigureAwait(false);
    List<SealedDocument> candidates = [.. await store.ReadEventsAsync(subjects, cancellationToken).ConfigureAwait(false)];
    await using (var scope = _scopes.CreateAsyncScope()) {
      foreach (var target in SubjectErasureCascade.Targets(scope.ServiceProvider.GetService<IPerspectiveRunnerRegistry>())) {
        if (!ProtectedTypes.IsDocument(target.Model)) {
          continue;
        }
        var rows = await store.ReadRowsAsync(target.Table, located, subjects, cancellationToken).ConfigureAwait(false);
        candidates.AddRange(rows);
        Guid[] snapshotStreams = [.. located.Concat(rows.Select(static r => r.Id.Id)).Distinct()];
        candidates.AddRange(await store.ReadSnapshotsAsync(target.PerspectiveName, snapshotStreams, cancellationToken).ConfigureAwait(false));
      }
    }
    var keys = _keys(versions);
    List<SealedDocument> found = [];
    run.Unreadable = 0;
    foreach (var candidate in candidates) {
      var resealed = ProtectedEnvelopeRewriter.Reseal(candidate.Json, keys, _cipher);
      run.Unreadable += resealed.Unreadable;
      if (resealed.Json is not null) {
        found.Add(candidate);
      }
    }
    return found;
  }

  private async ValueTask _rewriteAsync(Run run, SealedDocument[] batch, Dictionary<Guid, Held> versions, ISubjectKeyReencryptionStore store,
      CancellationToken cancellationToken) {
    var keys = _keys(versions);
    foreach (var document in batch) {
      // Re-sealed against the keys as they are now: a value of a key erased meanwhile is left as it is.
      if (ProtectedEnvelopeRewriter.Reseal(document.Json, keys, _cipher).Json is not { } json) {
        continue;
      }
      if (await store.ReplaceAsync(document, json, cancellationToken).ConfigureAwait(false)) {
        run.Documents.Add(document.Id);
        run.Rewritten++;
      } else {
        run.Changed++;
      }
    }
  }

  private static Dictionary<Guid, SubjectKeyVersions> _keys(Dictionary<Guid, Held> versions) =>
    versions.ToDictionary(static pair => pair.Key, static pair => new SubjectKeyVersions(pair.Value.Current, pair.Value.Previous));

  private sealed record Held(SubjectKeyRef Reference, SubjectKey Current, IReadOnlyDictionary<int, SubjectKey> Previous);

  private sealed class Run(HashSet<SubjectKeyRef> keys) {
    public HashSet<SubjectKeyRef> Keys { get; } = keys;
    public List<SealedDocumentId> Documents { get; } = [];
    public List<SubjectKeyRef> Erased { get; } = [];
    public int Unreadable { get; set; }
    public int Changed { get; set; }
    public int Rewritten { get; set; }
    public int Remaining { get; set; }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Rotated {Count} subject key(s)")]
  static partial void LogRotated(ILogger logger, int count);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Re-encrypted {Documents} document(s) under the current key versions; {Remaining} left; {Retired} earlier version(s) retired")]
  static partial void LogReencrypted(ILogger logger, int documents, int remaining, int retired);
}
