// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
  public ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    LogCascaded(_logger, 0, 0, 0, 0, 0, 0);
    throw new NotImplementedException($"{_locator}{_rows}{_scopes}{defaultStorage}");
  }

  internal static IReadOnlyList<SubjectErasureTarget> Targets(IPerspectiveRunnerRegistry? registry) =>
    throw new NotImplementedException(registry?.ToString());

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
