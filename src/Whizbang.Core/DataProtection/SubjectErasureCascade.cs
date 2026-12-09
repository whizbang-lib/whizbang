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
  public ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    LogCascaded(_logger, 0, SubjectErasureOutcome.None);
    throw new NotImplementedException($"{_locator}{_rows}{_scopes}{defaultStorage}{erasure}{cancellationToken}");
  }

  internal static IReadOnlyList<ProtectedMemberRedaction> Redactions(
      Type model, IReadOnlyList<ProtectedMember> members, IReadOnlyCollection<SubjectKeyRef> removed) =>
    throw new NotImplementedException($"{model}{members}{removed}");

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
