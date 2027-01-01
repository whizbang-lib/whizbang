// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The closed-run reclaim (#2695) on a database the Dapper runner migrated: <c>wh_reclaim_closed_saga_run</c> through the
/// driver's <see cref="IClosedRunReclaimer"/>. The scenarios are shared with the EF Core driver's tests
/// (<see cref="ClosedRunReclaimScenarios"/>).
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
public class DapperClosedRunReclaimTests : PostgresTestBase {
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  [Test]
  public Task Reclaim_RunNotFinalized_IsNeverCleanedAsync() => ClosedRunReclaimScenarios.RunNotFinalized_IsNeverCleanedAsync(ConnectionString);

  [Test]
  public Task Reclaim_FinalButNotClosed_IsNeverCleanedAsync() => ClosedRunReclaimScenarios.FinalButNotClosed_IsNeverCleanedAsync(ConnectionString);

  [Test]
  public Task Reclaim_ClosedInsideTheGrace_IsNeverCleanedAsync() => ClosedRunReclaimScenarios.ClosedInsideTheGrace_IsNeverCleanedAsync(ConnectionString);

  [Test]
  public Task Reclaim_GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync() => ClosedRunReclaimScenarios.GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync(ConnectionString);

  [Test]
  public Task Reclaim_ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync() => ClosedRunReclaimScenarios.ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync(ConnectionString);

  [Test]
  public Task Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync() => ClosedRunReclaimScenarios.PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync(ConnectionString);

  [Test]
  public Task Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync() => ClosedRunReclaimScenarios.GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync(ConnectionString);

  [Test]
  public Task Reclaim_PendingPerspectiveWork_DefersAndRetriesAsync() => ClosedRunReclaimScenarios.PendingPerspectiveWork_DefersAndRetriesAsync(ConnectionString);

  [Test]
  public Task Reclaim_DestructionHold_DefersAsync() => ClosedRunReclaimScenarios.DestructionHold_DefersAsync(ConnectionString);

  [Test]
  public Task Reclaim_Redelivered_IsANoOpAsync() => ClosedRunReclaimScenarios.Redelivered_IsANoOpAsync(ConnectionString);

  [Test]
  public Task Reclaim_Archive_SealsTheItemStreamsAndArchivesThePrefixAsync() => ClosedRunReclaimScenarios.Archive_SealsTheItemStreamsAndArchivesThePrefixAsync(ConnectionString);

  [Test]
  public Task Reclaim_LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync() => ClosedRunReclaimScenarios.LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync(ConnectionString);

  [Test]
  public Task Reclaim_DebugMode_RemovesNothingAsync() => ClosedRunReclaimScenarios.DebugMode_RemovesNothingAsync(ConnectionString);

  [Test]
  public Task Reclaim_NoClosingEvent_RemovesNothingAsync() => ClosedRunReclaimScenarios.NoClosingEvent_RemovesNothingAsync(ConnectionString);

  [Test]
  public Task Reclaim_ItemBatchWithoutTheRunStream_PurgesOnlyTheItemsAsync() => ClosedRunReclaimScenarios.ItemBatchWithoutTheRunStream_PurgesOnlyTheItemsAsync(ConnectionString);

  [Test]
  public Task Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync() => ClosedRunReclaimScenarios.Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync(ConnectionString);

  [Test]
  public Task Scan_ARunWhoseStreamIsArchived_IsNamedWithItsStreamsTenantAsync() => ClosedRunReclaimScenarios.Scan_ARunWhoseStreamIsArchived_IsNamedWithItsStreamsTenantAsync(ConnectionString);

  [Test]
  public Task Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync() => ClosedRunReclaimScenarios.Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync(ConnectionString);

  [Test]
  public Task Scan_ReadsTheClosedClaimIndex_NotTheClaimTableAsync() => ClosedRunReclaimScenarios.Scan_ReadsTheClosedClaimIndex_NotTheClaimTableAsync(ConnectionString);

  [Test]
  public Task Reclaim_UnknownDisposition_IsRefusedAsync() => ClosedRunReclaimScenarios.UnknownDisposition_IsRefusedAsync(ConnectionString);

  [Test]
  public async Task AddWhizbangPostgres_RegistersTheClosedRunReclaimer_AndItReclaimsOnThisDatabaseAsync() {
    var services = new ServiceCollection().AddLogging();
    services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, _noEntries, configureOptions: null);
    await using var provider = services.BuildServiceProvider();
    var reclaimer = provider.GetRequiredService<IClosedRunReclaimer>();

    var result = await reclaimer.ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = "saga-closed:Unknown:" + Guid.CreateVersion7(),
      Grace = TimeSpan.FromDays(7),
    });

    await Assert.That(reclaimer).IsTypeOf<PostgresClosedRunReclaimer>();
    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible)
      .Because("the registered reclaimer reaches the function through the connection's search path");
  }
}
