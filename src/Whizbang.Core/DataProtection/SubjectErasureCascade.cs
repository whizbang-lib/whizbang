// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The built-in <see cref="ISubjectErasureCascade"/> (#2980): finds the rows that hold an erased subject's data, through the
/// event store's subject index (the streams whose events name the subject) and each protected model's own
/// (<c>subject_ids</c> on its rows, whatever stream a row is keyed by), and clears what the erasure reaches in each:
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>The perspective's snapshots of those rows have the erased members removed first, so no rebuild or rewind
/// starts from one that still holds them; a snapshot is never deleted, because it may be the only copy of a truncated
/// stream's early history.</description></item>
/// <item><description>A row of an ephemeral stream (state-based, so it cannot be rebuilt) is purged.</description></item>
/// <item><description>A row of a model with a protected member stored as plaintext under an erased key is rebuilt from its
/// stream's events, which now read that member as redacted; a row keyed by a stream whose events do not name the subject,
/// which no rebuild reaches, has the members removed in place.</description></item>
/// <item><description>Otherwise, a model with a hashed lookup under an erased key has the hashes removed; its sealed values need
/// no rewrite, since their key is gone.</description></item>
/// </list>
/// <para>
/// Any step that fails throws, so the follower leaves its cursor and cascades the erasure again; every step is idempotent.
/// </para>
/// </remarks>
/// <param name="locator">Finds the streams that name the erased subjects.</param>
/// <param name="rows">The row-level work in the service's database.</param>
/// <param name="scopeFactory">The scopes the rebuilder, the perspective registry and the state-based check are resolved from.</param>
/// <param name="defaultStorage">The service's default projection storage, which a member that names none is stored in.</param>
/// <param name="logger">Logs each cascade.</param>
/// <param name="conversions">The members whose rows are not settled in their stored form (#3186): each is cleared as a
/// plaintext member is, since rows written before its change may hold it in plaintext. None when null.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public sealed partial class SubjectErasureCascade(
    ISubjectStreamLocator locator, ISubjectErasureRows rows, IServiceScopeFactory scopeFactory,
    Attributes.ProtectedStorage defaultStorage, ILogger<SubjectErasureCascade>? logger,
    ProtectedStorageConversions? conversions = null) : ISubjectErasureCascade {
  private readonly ISubjectStreamLocator _locator = locator ?? throw new ArgumentNullException(nameof(locator));
  private readonly ISubjectErasureRows _rows = rows ?? throw new ArgumentNullException(nameof(rows));
  private readonly IServiceScopeFactory _scopes = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
  private readonly ILogger _logger = logger ?? NullLogger<SubjectErasureCascade>.Instance;

  /// <inheritdoc />
  public async ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(erasure);
    var subjects = erasure.Removed.Select(static k => k.Subject).Distinct().ToArray();
    var streams = await _locator.FindStreamsAsync(subjects, cancellationToken).ConfigureAwait(false);
    var tally = new Tally([.. streams], [.. erasure.Removed.Select(static k => new ProtectedIndexSlice(k.DataClass, k.Purpose))]);
    await using var scope = _scopes.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var registry = services.GetService<IPerspectiveRunnerRegistry>();
    foreach (var target in Targets(registry)) {
      // A protected model whose rows record its subjects is found by them too, whatever stream a row is keyed by.
      var bySubject = ProtectedTypes.IsDocument(target.Model) && ProtectedTypes.SubjectSourcesOf(target.Model).Count > 0 ? subjects : null;
      if (streams.Count > 0 || bySubject is not null) {
        var found = await _rows.RowsAmongAsync(target.Table, streams, bySubject, cancellationToken).ConfigureAwait(false);
        if (found.Count > 0) {
          await _clearAsync(services, registry, target, found, erasure, tally, cancellationToken).ConfigureAwait(false);
        }
      }
    }
    var outcome = new SubjectErasureOutcome(streams.Count, tally.Rebuilt, tally.Purged, tally.Redacted, tally.Hashes, tally.Snapshots);
    LogCascaded(_logger, erasure.Sequence, outcome);
    return outcome;
  }

  // What the erasure clears in one perspective's rows: snapshots first, then purge, rebuild, redact or clear hashes.
  private async Task _clearAsync(IServiceProvider services, IPerspectiveRunnerRegistry? registry, SubjectErasureTarget target,
      IReadOnlyList<Guid> found, SubjectErasure erasure, Tally tally, CancellationToken cancellationToken) {
    var members = ProtectedTypes.MembersOf(target.Model).Where(m => tally.Slices.Contains(m.Slice)).ToList();
    var redactions = Redactions(target.Model, members, erasure.Removed);
    if (redactions.Count > 0) {
      // First, so no rebuild or rewind starts from a snapshot that still holds what the erasure clears.
      tally.Snapshots += await _rows.RedactSnapshotsAsync(target.PerspectiveName, found, redactions, cancellationToken).ConfigureAwait(false);
    }
    var stateBased = await PerspectiveRebuildRefusals.StateBasedAmongAsync(services, registry, target.PerspectiveName, found, cancellationToken)
      .ConfigureAwait(false);
    if (stateBased.Count > 0) {
      tally.Purged += await _rows.PurgeRowsAsync(target.Table, [.. found.Where(stateBased.Contains)], cancellationToken).ConfigureAwait(false);
    }
    List<Guid> sourced = [.. found.Where(s => !stateBased.Contains(s))];
    if (sourced.Count == 0) {
      return;
    }
    // #3186: a member converting between forms may still hold plaintext in rows written before the change, which destroying
    // the key does not erase, so its rows are rebuilt redacted as a plaintext member's are.
    if (members.Exists(m => m.StorageUnder(defaultStorage) == Attributes.ProtectedStorage.Plaintext
        || conversions?.IsUnsettled(target.Model, m.Name) == true)) {
      List<Guid> rebuildable = [.. sourced.Where(tally.Located.Contains)];
      List<Guid> elsewhere = [.. sourced.Where(s => !tally.Located.Contains(s))];
      if (rebuildable.Count > 0) {
        await _rebuildAsync(services, target, rebuildable, erasure, cancellationToken).ConfigureAwait(false);
        tally.Rebuilt += rebuildable.Count;
      }
      if (elsewhere.Count > 0) {
        // Keyed by a stream whose events do not name the subject: no rebuild reaches it, so the members go in place.
        tally.Redacted += await _rows.RedactRowsAsync(target.Table, elsewhere, redactions, cancellationToken).ConfigureAwait(false);
      }
    } else if (members.Exists(static m => m.Indexed)) {
      tally.Hashes += await _rows.ClearIndexHashesAsync(target.Table, erasure.Removed, sourced, cancellationToken).ConfigureAwait(false);
    }
  }

  // One cascade's counts, and what every perspective's step compares with.
  private sealed class Tally(HashSet<Guid> located, HashSet<ProtectedIndexSlice> slices) {
    public HashSet<Guid> Located { get; } = located;
    public HashSet<ProtectedIndexSlice> Slices { get; } = slices;
    public int Rebuilt { get; set; }
    public int Purged { get; set; }
    public int Redacted { get; set; }
    public int Hashes { get; set; }
    public int Snapshots { get; set; }
  }

  private static async Task _rebuildAsync(
      IServiceProvider services, SubjectErasureTarget target, List<Guid> streams, SubjectErasure erasure, CancellationToken cancellationToken) {
    var result = await services.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      target.PerspectiveName, streams, new RebuildOrigin(Trigger: RebuildTrigger.Erasure), cancellationToken).ConfigureAwait(false);
    if (!result.Success) {
      throw new SubjectErasureCascadeException(
        $"Erasure {erasure.Sequence}: rebuilding {target.PerspectiveName} redacted failed for {streams.Count} stream(s): "
        + $"{result.Error}. The erasure is cascaded again at the next poll.");
    }
  }

  /// <summary>
  /// The members of <paramref name="model"/> an erasure clears, as stored: each member's name in the stored document
  /// (from the serializer metadata, its own name when the model has none), the name of the subject id member a plaintext
  /// value belongs to, and the subjects whose key of the member's class and purpose was removed.
  /// </summary>
  internal static IReadOnlyList<ProtectedMemberRedaction> Redactions(
      Type model, IReadOnlyList<ProtectedMember> members, IReadOnlyCollection<SubjectKeyRef> removed) {
    if (members.Count == 0) {
      return [];
    }
    var stored = new Dictionary<string, string>(StringComparer.Ordinal);
    if (ProtectedIndex.PersistenceOptions().TryGetTypeInfo(model, out var info)) {
      foreach (var property in info.Properties) {
        // A member under a former name is only read (#3375): what is stored is under its own.
        if (property.Get is not null && property.CustomConverter is IProtectedDocumentMember converter) {
          stored[converter.Member.Name] = property.Name;
        }
      }
    }
    var sources = ProtectedTypes.SubjectSourcesOf(model);
    return [.. members.Select(m => new ProtectedMemberRedaction(
      stored.GetValueOrDefault(m.Name, m.Name),
      m.SubjectIndex < sources.Count ? sources[m.SubjectIndex].JsonName : null,
      m.DataClass, m.Purpose,
      [.. removed.Where(k => k.DataClass == m.DataClass && k.Purpose == m.Purpose).Select(static k => k.Subject).Distinct()]) {
        SubjectColumn = m.SubjectIndex < sources.Count ? sources[m.SubjectIndex].Column : null,
      })];
  }

  /// <summary>
  /// The perspectives registered in this process, with the table and model of each, from the generated perspective
  /// registry: the ones <paramref name="registry"/> runs when one is given.
  /// </summary>
  /// <param name="registry">The service's perspective registry, or <see langword="null"/> for every registered perspective.</param>
  /// <returns>Each perspective's name, table and model, once.</returns>
  internal static IReadOnlyList<SubjectErasureTarget> Targets(IPerspectiveRunnerRegistry? registry) {
    var models = PerspectiveDocumentModels.GetRegistered().ToDictionary(static m => m.Table, static m => m.Model, StringComparer.Ordinal);
    var runs = registry?.GetRegisteredPerspectives().Select(static p => p.ClrTypeName).ToHashSet(StringComparer.Ordinal);
    var targets = new List<SubjectErasureTarget>();
    foreach (var payload in PerspectiveRegistryPayloads.Registered) {
      using var document = JsonDocument.Parse(payload.Json);
      foreach (var entry in document.RootElement.EnumerateArray()) {
        var perspective = entry.GetProperty("PerspectiveName").GetString()!;
        var table = entry.GetProperty("TableName").GetString()!;
        if (runs?.Contains(perspective) != false && models.TryGetValue(table, out var model)
            && !targets.Exists(t => t.PerspectiveName == perspective && t.Table == table)) {
          targets.Add(new SubjectErasureTarget(perspective, table, model));
        }
      }
    }
    return targets;
  }

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Erasure {Sequence} cascaded: {Outcome}")]
  static partial void LogCascaded(ILogger logger, long sequence, SubjectErasureOutcome outcome);
}

/// <summary>One perspective an erasure cascade visits: its name, its table and its model.</summary>
/// <param name="PerspectiveName">The perspective, as its cursors and rebuilds name it.</param>
/// <param name="Table">The table its rows live in.</param>
/// <param name="Model">The model its rows hold.</param>
internal sealed record SubjectErasureTarget(string PerspectiveName, string Table, Type Model);

/// <summary>
/// A step of an erasure cascade failed (#2980): the cursor stays, and the erasure is cascaded again at the next poll. The
/// key destroy itself has already erased the data; what waits is clearing this service's copies.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
public sealed class SubjectErasureCascadeException : Exception {
  /// <summary>Creates the exception.</summary>
  public SubjectErasureCascadeException() {
  }

  /// <summary>Creates the exception with what failed.</summary>
  /// <param name="message">What failed.</param>
  public SubjectErasureCascadeException(string message) : base(message) {
  }

  /// <summary>Creates the exception with what failed and why.</summary>
  /// <param name="message">What failed.</param>
  /// <param name="innerException">Why.</param>
  public SubjectErasureCascadeException(string message, Exception innerException) : base(message, innerException) {
  }
}
