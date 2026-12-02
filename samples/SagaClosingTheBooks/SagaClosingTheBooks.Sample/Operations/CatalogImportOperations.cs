// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using SagaClosingTheBooks.Contracts.Sagas;
using Whizbang.Sagas;

namespace SagaClosingTheBooks.Sample.Operations;

/// <summary>
/// What an application does with a catalog import run: start it, run its items, cancel it, re-drive it when it stalls,
/// and start it over once it is closed. Nothing here closes a run or abandons one: the framework does both.
/// </summary>
/// <remarks>
/// <para>
/// A run ends exactly once, by completion, cancel or abandonment (its <c>AbandonAfter</c> elapsed with no outcome), and
/// from that moment refuses new work: an item that starts or reports late gets <see cref="SagaRunClosedException"/>, a
/// command refusal, so it is neither retried nor dead-lettered. Once its in-flight items are quiet the framework closes
/// its books with a <see cref="SagaClosedEvent"/>.
/// </para>
/// </remarks>
/// <param name="saga">The generated service of the saga.</param>
public sealed class CatalogImportOperations(ImportCatalogSaga.Service saga) {

  /// <summary>Starts a run that imports <paramref name="productIds"/> for <paramref name="catalogId"/>.</summary>
  public async Task<SagaContext> StartAsync(Guid catalogId, IReadOnlyList<string> productIds, CancellationToken cancellationToken) {
    var run = new SagaContext(Whizbang.Core.ValueObjects.TrackedGuid.New(), catalogId);
    await saga.InitiateSagaAsync(run, productIds, hookNames: null, cancellationToken);
    return run;
  }

  /// <summary>
  /// Imports one product. After the run ended, the first call refuses with <see cref="SagaRunClosedException"/>, which
  /// ends this item's command with no retry.
  /// </summary>
  public async Task ImportProductAsync(SagaContext run, string productId, Func<CancellationToken, Task> import, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(import);
    await saga.UpdateItemAsync(run, productId, SagaItemState.Running, displayName: null, cancellationToken);
    try {
      await import(cancellationToken);
    } catch (Exception ex) when (ex is not SagaRunClosedException and not OperationCanceledException) {
      await saga.FailItemAsync(run, productId, ex.Message, ex.ToString(), displayName: null, cancellationToken);
      return;
    }
    await saga.UpdateItemAsync(run, productId, SagaItemState.Completed, displayName: null, cancellationToken);
  }

  /// <summary>
  /// Cancels the run: it is rolled back at once, refuses new work, and closes once its items are quiet. Canceling a run
  /// that already ended changes nothing and says how it ended.
  /// </summary>
  public Task<SagaCancelResult> CancelAsync(SagaContext run, string reason, CancellationToken cancellationToken) =>
    saga.CancelSagaAsync(run, reason, cancellationToken);

  /// <summary>
  /// Re-drives a stalled run: the watchdog gave up waiting, which is not an ending. Allowed until the run's abandon
  /// timeframe ends it, and it does not move that deadline. A run that already ended refuses it.
  /// </summary>
  public Task<bool> ReDriveStalledAsync(SagaContext run, CancellationToken cancellationToken) =>
    saga.ReDriveStalledSagaAsync(run, cancellationToken);

  /// <summary>Whether the run is open, final (its ending decided) or closed (its books closed).</summary>
  public Task<SagaRunState> StateOfAsync(SagaContext run, CancellationToken cancellationToken) =>
    saga.GetRunStateAsync(run, cancellationToken);

  /// <summary>
  /// Starts a closed run over as a new run linked to it. A run is never revived: its compensators may already have
  /// discarded what a revived commit would apply. A run that is not closed yet refuses with
  /// <see cref="SagaRunOpenException"/>.
  /// </summary>
  public Task<SagaContext> StartOverAsync(SagaContext closedRun, IReadOnlyList<string> productIds, CancellationToken cancellationToken) =>
    saga.StartOverAsync(closedRun, productIds, hookNames: null, reason: "catalog import started over", cancellationToken);
}
