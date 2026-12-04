// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The holds a rebuild of a strict perspective (<see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/>) takes on the
/// streams it rewrites in place (#2788), so a worker's write never lands between the rebuild's.
/// </summary>
/// <remarks>
/// <para>
/// Taking a hold raises the cursor's generation and marks the cursor held by the rebuild until a deadline. A worker's row
/// write fenced at an older generation is refused, and so is one at the new generation while the hold is live: the worker
/// leaves the stream, and reads it again after the hold is released or lapses. The rebuild's own writes carry the hold and
/// land only while it is live, so a rebuild that stalled past its deadline cannot write over a worker that resumed.
/// </para>
/// <para>
/// The rebuild writes its cursors through <see cref="CompleteAsync"/>, which writes each one only while its hold is live
/// and releases the hold in the same statement, so the worker resumes after the rebuild's position and never from the one
/// before it. A stream archived whole takes no hold: no worker writes its row.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs</tests>
public interface IPerspectiveRebuildHolds {
  /// <summary>True when a real implementation is registered; the framework's null default returns false.</summary>
  bool IsConfigured => true;

  /// <summary>Takes the holds of <paramref name="holder"/> on the streams, for <paramref name="holdFor"/>.</summary>
  /// <param name="perspectiveName">The perspective being rebuilt.</param>
  /// <param name="streamIds">The streams the rebuild rewrites next.</param>
  /// <param name="holder">The rebuild's hold id, which its writes carry.</param>
  /// <param name="holdFor">How long the holds last unless released first.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each held stream's generation, which the rebuild's writes carry; a stream archived whole is absent.</returns>
  Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
    string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken = default);

  /// <summary>
  /// Writes the rebuild's cursors, each only while <paramref name="holder"/>'s hold on it is live, and releases those
  /// holds; a stream archived whole has its cursor parked as an unheld rebuild parks it.
  /// </summary>
  /// <param name="completions">The rebuild's cursor completions.</param>
  /// <param name="holder">The rebuild's hold id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams whose hold had lapsed or been taken over, whose cursors were not written.</returns>
  Task<IReadOnlyList<Guid>> CompleteAsync(
    IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken = default);

  /// <summary>Releases <paramref name="holder"/>'s holds on the streams, leaving their cursors as they are.</summary>
  /// <param name="perspectiveName">The perspective being rebuilt.</param>
  /// <param name="streamIds">The streams to release.</param>
  /// <param name="holder">The rebuild's hold id.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task ReleaseAsync(string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken = default);
}

/// <summary>
/// The framework's null default for <see cref="IPerspectiveRebuildHolds"/>: reports
/// <see cref="IPerspectiveRebuildHolds.IsConfigured"/> false, so a rebuild in place of a strict perspective is refused
/// rather than run unheld. Callers check the flag first and this implementation throws if they do not.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderStrictHoldTests.cs</tests>
public sealed class NullPerspectiveRebuildHolds : IPerspectiveRebuildHolds, INullDefault {
  private const string NOT_REGISTERED = "No perspective rebuild holds are registered; a storage driver supplies them. Check IsConfigured before calling.";

  private NullPerspectiveRebuildHolds() { }

  /// <summary>The shared instance.</summary>
  public static NullPerspectiveRebuildHolds Instance { get; } = new();

  /// <inheritdoc />
  public bool IsConfigured => false;

  /// <inheritdoc />
  public Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
      string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task<IReadOnlyList<Guid>> CompleteAsync(
      IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task ReleaseAsync(string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);
}
