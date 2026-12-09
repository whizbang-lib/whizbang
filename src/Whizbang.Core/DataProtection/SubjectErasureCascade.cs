// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The built-in <see cref="ISubjectErasureCascade"/> (#2980): finds the service's streams that name an erased subject
/// through the event store's subject index, deletes their perspective snapshots, and then, for each perspective with rows
/// for them, clears what the erasure reaches:
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>A stream whose events are ephemeral (state-based, so it cannot be rebuilt) has its rows purged.</description></item>
/// <item><description>A Sourced stream of a model with a protected member stored as plaintext under an erased key is rebuilt
/// from its events, which now read that member as redacted.</description></item>
/// <item><description>Otherwise, a model with a hashed lookup under an erased key has the hashes removed; its sealed values need
/// no rewrite, since their key is gone.</description></item>
/// </list>
/// <para>
/// Snapshots go first, so the rebuild never starts from one taken before the erasure. Any step that fails throws, so the
/// follower leaves its cursor and cascades the erasure again; every step is idempotent.
/// </para>
/// </remarks>
/// <param name="locator">Finds the streams that name the erased subjects.</param>
/// <param name="rows">The row-level work in the service's database.</param>
/// <param name="scopeFactory">The scopes the rebuilder, the perspective registry and the state-based check are resolved from.</param>
/// <param name="defaultStorage">The service's default projection storage, which a member that names none is stored in.</param>
/// <param name="logger">Logs each cascade.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureCascadeTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public sealed partial class SubjectErasureCascade(
    ISubjectStreamLocator locator, ISubjectErasureRows rows, IServiceScopeFactory scopeFactory,
    Attributes.ProtectedStorage defaultStorage, ILogger<SubjectErasureCascade>? logger) : ISubjectErasureCascade {
  private readonly ISubjectStreamLocator _locator = locator ?? throw new ArgumentNullException(nameof(locator));
  private readonly ISubjectErasureRows _rows = rows ?? throw new ArgumentNullException(nameof(rows));
  private readonly IServiceScopeFactory _scopes = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
  private readonly ILogger _logger = logger ?? NullLogger<SubjectErasureCascade>.Instance;

  /// <inheritdoc />
  public async ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(erasure);
    var streams = await _locator.FindStreamsAsync([.. erasure.Removed.Select(static k => k.Subject).Distinct()], cancellationToken)
      .ConfigureAwait(false);
    if (streams.Count == 0) {
      LogCascaded(_logger, erasure.Sequence, 0, 0, 0, 0, 0);
      return SubjectErasureOutcome.None;
    }
    var snapshots = await _rows.InvalidateSnapshotsAsync(streams, cancellationToken).ConfigureAwait(false);
    var slices = erasure.Removed.Select(static k => new ProtectedIndexSlice(k.DataClass, k.Purpose)).ToHashSet();
    int rebuilt = 0, purged = 0, hashes = 0;
    await using var scope = _scopes.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var registry = services.GetService<IPerspectiveRunnerRegistry>();
    foreach (var target in Targets(registry)) {
      var withRows = await _rows.RowsAmongAsync(target.Table, streams, cancellationToken).ConfigureAwait(false);
      if (withRows.Count == 0) {
        continue;
      }
      var stateBased = await PerspectiveRebuildRefusals.StateBasedAmongAsync(services, registry, target.PerspectiveName, withRows, cancellationToken)
        .ConfigureAwait(false);
      if (stateBased.Count > 0) {
        purged += await _rows.PurgeRowsAsync(target.Table, [.. withRows.Where(stateBased.Contains)], cancellationToken).ConfigureAwait(false);
      }
      List<Guid> sourced = [.. withRows.Where(s => !stateBased.Contains(s))];
      if (sourced.Count == 0) {
        continue;
      }
      var members = ProtectedTypes.MembersOf(target.Model).Where(m => slices.Contains(m.Slice)).ToList();
      if (members.Exists(m => m.StorageUnder(defaultStorage) == Attributes.ProtectedStorage.Plaintext)) {
        var result = await services.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
          target.PerspectiveName, sourced, new RebuildOrigin(Trigger: RebuildTrigger.Erasure), cancellationToken).ConfigureAwait(false);
        if (!result.Success) {
          throw new SubjectErasureCascadeException(
            $"Erasure {erasure.Sequence}: rebuilding {target.PerspectiveName} redacted failed for {sourced.Count} stream(s): "
            + $"{result.Error}. The erasure is cascaded again at the next poll.");
        }
        rebuilt += sourced.Count;
      } else if (members.Exists(static m => m.Indexed)) {
        hashes += await _rows.ClearIndexHashesAsync(target.Table, erasure.Removed, sourced, cancellationToken).ConfigureAwait(false);
      }
    }
    LogCascaded(_logger, erasure.Sequence, streams.Count, rebuilt, purged, hashes, snapshots);
    return new SubjectErasureOutcome(streams.Count, rebuilt, purged, hashes, snapshots);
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
    Message = "Erasure {Sequence} cascaded: {Streams} stream(s) located, {Rebuilt} rebuilt redacted, {Purged} ephemeral row(s) purged, {Hashes} row(s) of hashed lookups cleared, {Snapshots} snapshot(s) invalidated")]
  static partial void LogCascaded(ILogger logger, long sequence, int streams, int rebuilt, int purged, int hashes, int snapshots);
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
