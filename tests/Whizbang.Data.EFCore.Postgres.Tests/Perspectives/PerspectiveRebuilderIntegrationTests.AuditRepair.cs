// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2344: the integrity audit's coverage-gap auto-repair. Service A's audit finds a stream its own perspective never
/// folded and rebuilds it in service A, through the same handling the rebuild command's receptor runs. Service B,
/// reached over the wire from A, receives no rebuild command: a command sent through the dispatcher is a system command,
/// broadcast to every service, and B would rebuild whatever of the perspective it hosts for a gap that was never its own.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#auto-repair-is-local</docs>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveRebuildRequestHandler.cs</code-under-test>
public partial class PerspectiveRebuilderIntegrationTests {
  [Test]
  public async Task TheAuditsRepair_RebuildsItsOwnGap_AndPutsNothingOnTheWireAsync() {
    var gapStream = Guid.NewGuid();
    var wireToServiceB = new ServiceWire();
    await using var serviceA = _buildRebuildServices(services => {
      services.AddScoped<IDispatcher>(sp => new RecordingRebuildDispatcher(sp.GetRequiredService<PublishedEventLog>(), wireToServiceB));
      services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()));
      // #2724: the rebuild handling records the repair in the service's operations ledger, on its own database
      services.AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, null));
      services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
        new Whizbang.Core.Observability.ServiceInstanceProvider(Guid.NewGuid(), "service-a", "test-host", 1));
      services.AddRebuildCommandHandling();
    });

    // Settled history service A's perspective never folded: no cursor, no pending work.
    await using (var appendScope = serviceA.CreateAsyncScope()) {
      await _appendEventAsync(appendScope.ServiceProvider.GetRequiredService<IEventStore>(), gapStream,
        new RebuildCreditedEvent { StreamId = gapStream, Amount = 10m });
    }
    await _makeACoverageGapAsync(gapStream, RebuildBalancePerspectiveName);

    var worker = new IntegrityAuditWorker(
      serviceA.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, MaxAutoRebuildsPerAudit = 1 }),
      NullLogger<IntegrityAuditWorker>.Instance);
    await worker.RunAuditOnceAsync(CancellationToken.None);

    await using var verifyContext = CreateDbContext();
    var cursor = await verifyContext.Set<PerspectiveCursorRecord>().AsNoTracking()
      .FirstOrDefaultAsync(c => c.StreamId == gapStream && c.PerspectiveName == RebuildBalancePerspectiveName);
    await Assert.That(cursor).IsNotNull()
      .Because("the audit repairs the gap in the service that found it, through the rebuild handling registered there");
    await Assert.That(cursor!.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(wireToServiceB.Inbox.OfType<RebuildPerspectiveCommand>()).IsEmpty()
      .Because("the gap is service A's own: a rebuild command on the wire would make every service hosting the " +
               "perspective rebuild a stream it never found missing (#2344)");
    await Assert.That(wireToServiceB.Inbox.OfType<PerspectiveCoverageGapDetected>().Single().AutoRebuildRequested).IsTrue()
      .Because("the gap is still reported, and the report says a repair was made");
    var repair = await serviceA.GetRequiredService<Whizbang.Core.Operations.IOperationLedger>()
      .ReadLastStreamRebuildAsync(RebuildBalancePerspectiveName, gapStream, CancellationToken.None);
    await Assert.That(repair).IsNotNull().Because("every rebuild the handling runs is recorded in the operations ledger (#2724)");
    await Assert.That(repair!.Operation.RequestedBy).IsEqualTo(Whizbang.Core.Operations.OperationRequesters.INTEGRITY_AUDIT);
    await Assert.That(repair.Operation.State).IsEqualTo(Whizbang.Core.Operations.OperationState.Succeeded);
  }

  [Test]
  public async Task ABacklogPastTheCatchUpThreshold_IsRepairedInBulk_ThroughTheRebuildQueueAsync() {
    // #3294: more gaps of one perspective than the catch-up threshold (default 50). On the per-stream path one audit
    // repaired MaxAutoRebuildsPerAudit (default 5) of them, so a backlog of hundreds of thousands took years.
    var gapStreams = Enumerable.Range(0, 60).Select(_ => Guid.CreateVersion7()).ToList();
    await using var serviceA = _buildRebuildServices(services => {
      services.AddScoped<IDispatcher>(sp => new RecordingRebuildDispatcher(sp.GetRequiredService<PublishedEventLog>(), new ServiceWire()));
      services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()));
      services.AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, null));
      services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
        new Whizbang.Core.Observability.ServiceInstanceProvider(Guid.NewGuid(), "service-a", "test-host", 1));
      services.AddRebuildCommandHandling();
    });
    await using (var appendScope = serviceA.CreateAsyncScope()) {
      var store = appendScope.ServiceProvider.GetRequiredService<IEventStore>();
      foreach (var stream in gapStreams) {
        await _appendEventAsync(store, stream, new RebuildCreditedEvent { StreamId = stream, Amount = 1m });
      }
    }
    foreach (var stream in gapStreams) {
      await _makeACoverageGapAsync(stream, RebuildBalancePerspectiveName);
    }

    var worker = new IntegrityAuditWorker(
      serviceA.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped }),
      NullLogger<IntegrityAuditWorker>.Instance);
    await worker.RunAuditOnceAsync(CancellationToken.None);
    // The rebuild queue's worker runs what the audit queued, as it does on the host.
    var queueWorker = new RebuildBackgroundWorker(serviceA.GetRequiredService<RebuildBackgroundQueue>(),
      serviceA.GetRequiredService<IServiceScopeFactory>(), NullLogger<RebuildBackgroundWorker>.Instance,
      Options.Create(new Whizbang.Core.Operations.OperationLedgerOptions()), null, null);
    await queueWorker.RunOnceAsync(CancellationToken.None);

    await using var verifyContext = CreateDbContext();
    var covered = await verifyContext.Set<PerspectiveCursorRecord>().AsNoTracking()
      .CountAsync(c => gapStreams.Contains(c.StreamId) && c.PerspectiveName == RebuildBalancePerspectiveName);
    await Assert.That(covered).IsEqualTo(gapStreams.Count)
      .Because("one audit queues a bulk catch-up of the perspective, and the rebuild queue repairs every gap stream");
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT state FROM wh_operations
       WHERE requested_by = 'integrity-audit' AND perspective_name = @perspective AND stream_ids IS NULL
      """;
    cmd.Parameters.AddWithValue("perspective", RebuildBalancePerspectiveName);
    var states = new List<string>();
    await using (var reader = await cmd.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        states.Add(reader.GetString(0));
      }
    }
    await Assert.That(states).IsEquivalentTo(["succeeded"])
      .Because("the catch-up is one operation of the rebuild queue, recorded in the operations ledger as the audit's");
  }

  /// <summary>Ages and sequences the stream's events past the settle window and associates their type with the perspective.</summary>
  private async Task _makeACoverageGapAsync(Guid stream, string perspective) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      UPDATE wh_event_store
         SET created_at = NOW() - INTERVAL '2 hours',
             commit_sequence = COALESCE(commit_sequence, nextval('wh_commit_seq'))
       WHERE stream_id = @stream;
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT event_type, event_type, 'perspective', @perspective, 'service-a'
        FROM wh_event_store WHERE stream_id = @stream
      ON CONFLICT DO NOTHING;
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue(nameof(perspective), perspective);
    await cmd.ExecuteNonQueryAsync();
  }
}
