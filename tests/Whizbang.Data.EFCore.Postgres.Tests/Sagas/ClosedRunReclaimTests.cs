// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Tests.Shared;

namespace Whizbang.Data.EFCore.Postgres.Tests.Sagas;

/// <summary>
/// The closed-run reclaim (#2695) on a database the EF Core runner migrated: <c>wh_reclaim_closed_saga_run</c> through the
/// driver's <see cref="IClosedRunReclaimer"/>. The scenarios are shared with the Dapper driver's tests
/// (<see cref="ClosedRunReclaimScenarios"/>).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresClosedRunReclaimer.cs</code-under-test>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
[Category("Integration")]
[Category("Shard5")]
public class ClosedRunReclaimTests : EFCoreTestBase {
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
  public Task Reclaim_AnItemStreamWaitingForItsReplay_DefersAsync() => ClosedRunReclaimScenarios.AnItemStreamWaitingForItsReplay_DefersAsync(ConnectionString);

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
  public Task Release_AClosedRunWhoseTriggerDeadLettered_IsNamedToBeArmedAgainInItsTenantAsync() =>
    ClosedRunReclaimScenarios.Release_AClosedRunWhoseTriggerDeadLettered_IsNamedToBeArmedAgainInItsTenantAsync(ConnectionString);

  [Test]
  public Task Release_ARunWithNoClosingEvent_IsNamedWithNoTenantAndTheEmptyEntity_ThroughTheSchemaAsync() =>
    ClosedRunReclaimScenarios.Release_ARunWithNoClosingEvent_IsNamedWithNoTenantAndTheEmptyEntity_ThroughTheSchemaAsync(ConnectionString);

  [Test]
  public Task Reclaim_UnknownDisposition_IsRefusedAsync() => ClosedRunReclaimScenarios.UnknownDisposition_IsRefusedAsync(ConnectionString);

  [Test]
  public async Task Driver_RegistersTheClosedRunReclaimerAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<ReclaimRegistrationDbContext>(options => options.UseNpgsql("Host=localhost;Database=unused")
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning)));
    services.AddSingleton(NpgsqlDataSource.Create("Host=localhost;Database=unused"));
    var selector = new WhizbangPerspectiveBuilder(services).WithEFCore<ReclaimRegistrationDbContext>();
    _ = selector.WithDriver.Postgres;

    await using var sp = services.BuildServiceProvider();

    await Assert.That(sp.GetRequiredService<IClosedRunReclaimer>()).IsTypeOf<PostgresClosedRunReclaimer>();
  }

  /// <summary>A reclaimer given the service's schema qualifies the function with it, as the EF Core driver registers it.</summary>
  [Test]
  public async Task Reclaimer_WithASchema_CallsTheFunctionInThatSchemaAsync() {
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    var reclaimer = new PostgresClosedRunReclaimer(dataSource.OpenConnectionAsync, schema: "public");

    var result = await reclaimer.ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = "saga-closed:Unknown:" + Guid.CreateVersion7(),
      Grace = TimeSpan.FromDays(7),
    });

    await Assert.That(result.Status).IsEqualTo(ClosedRunReclaimStatus.NotEligible);
  }

  /// <summary>A reclaimer given the service's schema scans through the function in that schema (#2762).</summary>
  [Test]
  public async Task Reclaimer_WithASchema_ScansThroughTheFunctionInThatSchemaAsync() {
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    var reclaimer = new PostgresClosedRunReclaimer(dataSource.OpenConnectionAsync, schema: "public");

    var scan = await reclaimer.ScanClosedRunsAsync(null, 10, "Reclaim.Tests.RunClosed, Reclaim.Tests");

    await Assert.That(scan).IsNotNull();
    await Assert.That(scan!.Unarmed).IsEmpty();
    await Assert.That(scan.ResumeAfter).IsNull();
  }

  /// <summary>A scan with no window, or with no closing event type to read the tenant from, is refused before connecting.</summary>
  [Test]
  public async Task Reclaimer_ScanWithoutAWindowOrAClosingEventType_IsRefusedBeforeConnectingAsync() {
    var reclaimer = new PostgresClosedRunReclaimer(_ => throw new InvalidOperationException("no connection is opened"));

    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await reclaimer.ScanClosedRunsAsync(null, 0, "t"));
    await Assert.ThrowsAsync<ArgumentException>(async () => await reclaimer.ScanClosedRunsAsync(null, 10, " "));
  }

  [Test]
  public async Task Reclaimer_ARunStreamWithoutItsClosingEventType_IsRefusedBeforeConnectingAsync() {
    var reclaimer = new PostgresClosedRunReclaimer(_ => throw new InvalidOperationException("no connection is opened"));

    var refused = await Assert.ThrowsAsync<ArgumentException>(async () => await reclaimer.ReclaimAsync(new ClosedRunReclaimRequest {
      ClosedClaimKey = "saga-closed:x:y",
      Grace = TimeSpan.FromDays(7),
      RunStreamId = Guid.CreateVersion7(),
    }));

    await Assert.That(refused!.Message).Contains("closing event");
  }

  [Test]
  [Arguments("reclaimed", ClosedRunReclaimStatus.Reclaimed)]
  [Arguments("not_eligible", ClosedRunReclaimStatus.NotEligible)]
  [Arguments("debug_skipped", ClosedRunReclaimStatus.DebugSkipped)]
  [Arguments("blocked", ClosedRunReclaimStatus.Blocked)]
  [Arguments("held", ClosedRunReclaimStatus.Held)]
  [Arguments("cursor_behind", ClosedRunReclaimStatus.CursorBehind)]
  [Arguments("awaiting_seal", ClosedRunReclaimStatus.AwaitingSeal)]
  [Arguments("no_closing_event", ClosedRunReclaimStatus.NoClosingEvent)]
  [Arguments("a_status_from_a_newer_function", ClosedRunReclaimStatus.Unrecognized)]
  public async Task Reclaimer_ReadsEveryStatusTheFunctionReturns_AndAnUnknownOneAsUnrecognizedAsync(string status, ClosedRunReclaimStatus expected) {
    await Assert.That(PostgresClosedRunReclaimer.StatusOf(status)).IsEqualTo(expected);
  }

  [Test]
  public async Task Result_OnlyTheGuardsOfTheRemovalAndAnUnknownStatusAreDeferralsAsync() {
    ClosedRunReclaimStatus[] deferred = [ClosedRunReclaimStatus.DebugSkipped, ClosedRunReclaimStatus.Blocked, ClosedRunReclaimStatus.Held,
      ClosedRunReclaimStatus.CursorBehind, ClosedRunReclaimStatus.AwaitingSeal, ClosedRunReclaimStatus.AwaitingReplay,
      ClosedRunReclaimStatus.Unrecognized];
    foreach (var status in Enum.GetValues<ClosedRunReclaimStatus>()) {
      await Assert.That(new ClosedRunReclaimResult(status, null, 0, 0).IsDeferred).IsEqualTo(deferred.Contains(status))
        .Because($"{status} is {(deferred.Contains(status) ? "" : "not ")}a deferral");
    }
  }

  [Test]
  public async Task Reclaimer_NamesEachDispositionAsTheFunctionDoesAsync() {
    await Assert.That(PostgresClosedRunReclaimer.DispositionName(ClosedRunDisposition.Delete)).IsEqualTo("Delete");
    await Assert.That(PostgresClosedRunReclaimer.DispositionName(ClosedRunDisposition.Archive)).IsEqualTo("Archive");
  }

  private sealed class ReclaimRegistrationDbContext(DbContextOptions<ReclaimRegistrationDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema("reclaim_registration");
  }
}
