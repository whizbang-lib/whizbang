// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2713, #2714: the database side of fleet-wide requests (migration 861): a fleet request is written only above the
/// fleet sequence the row holds; a runtime request keeps that sequence and clears an expiry; the fleet-state view keeps
/// each instance's newest report and every answer; the dry-run ledger appends each suppressed effect without a payload.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#ordering</docs>
[Category("Shard2")]
public class OperatingFleetSqlTests : EFCoreTestBase {
  private PgOperatingStateStore _store() => new(
    Options.Create(new WhizbangNotificationOptions()),
    new ConfigurationBuilder().Build(),
    new DriverConnectionStringFallback(ConnectionString));

  private static RequestOperatingModeChange _request(string mode, long sequence, DateTimeOffset? expiresAt = null) =>
    new(mode, OperatingModeScope.AllServices, "incident", "operator-1", Guid.NewGuid(), sequence, expiresAt);

  private async Task<long> _countAsync(string sql, CancellationToken ct) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(ct);
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (long)(await cmd.ExecuteScalarAsync(ct))!;
  }

  [Test]
  public async Task FleetRequest_IsWrittenOnlyAboveTheFleetSequence_WithItsHistoryAndAnnouncementAsync(CancellationToken cancellationToken) {
    var store = _store();
    var expiresAt = DateTimeOffset.UnixEpoch.AddYears(60);
    var first = _request(OperatingModes.ISOLATED, 10, expiresAt);

    var written = await store.WriteFleetAsync(first, OperatingModes.ISOLATED, null, cancellationToken);
    var stale = await store.WriteFleetAsync(_request(OperatingModes.NORMAL, 10), OperatingModes.NORMAL, null, cancellationToken);
    var older = await store.WriteFleetAsync(_request(OperatingModes.NORMAL, 9), OperatingModes.NORMAL, null, cancellationToken);

    await Assert.That(written!.Sequence).IsEqualTo(1);
    await Assert.That(stale).IsNull();
    await Assert.That(older).IsNull();
    var row = await store.ReadAsync(cancellationToken);
    await Assert.That(row!.Source).IsEqualTo(OperatingStateSource.Fleet);
    await Assert.That(row.FleetSequence).IsEqualTo(10);
    await Assert.That(row.FleetRequestId).IsEqualTo(first.RequestId);
    await Assert.That(row.ExpiresAt).IsEqualTo(expiresAt);
    await Assert.That(row.Mode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_operating_state_history WHERE source = 'Fleet'", cancellationToken)).IsEqualTo(1);
    await Assert.That(await _countAsync(
      "SELECT count(*) FROM wh_signals WHERE wire_name = 'operating-state-changed'", cancellationToken)).IsEqualTo(1);

    var newer = await store.WriteFleetAsync(_request(OperatingModes.NORMAL, 11), OperatingModes.NORMAL, Guid.NewGuid(), cancellationToken);
    await Assert.That(newer!.Sequence).IsEqualTo(2);
    await Assert.That((await store.ReadAsync(cancellationToken))!.ExpiresAt).IsNull();
  }

  [Test]
  public async Task ARuntimeRequestAfterAFleetRequest_KeepsTheFleetSequence_AndClearsTheExpiryAsync(CancellationToken cancellationToken) {
    var store = _store();
    var fleet = _request(OperatingModes.ISOLATED, 42, DateTimeOffset.UnixEpoch.AddYears(60));
    _ = await store.WriteFleetAsync(fleet, OperatingModes.ISOLATED, null, cancellationToken);

    _ = await store.WriteAsync(OperatingModes.READ_ONLY, Guid.NewGuid(), "maintenance", "operator-2", null, cancellationToken);

    var row = await store.ReadAsync(cancellationToken);
    await Assert.That(row!.Source).IsEqualTo(OperatingStateSource.Runtime);
    await Assert.That(row.FleetSequence).IsEqualTo(42);
    await Assert.That(row.FleetRequestId).IsEqualTo(fleet.RequestId);
    await Assert.That(row.ExpiresAt).IsNull();
  }

  private static OperatingModeChanged _changed(string service, Guid instance, string to, DateTimeOffset at, Guid? requestId = null, long sequence = 0) => new() {
    StreamId = OperatingModeEventStreams.For(service),
    Service = service,
    Instance = instance,
    OccurredAt = at,
    From = OperatingModes.NORMAL,
    To = to,
    Source = requestId is null ? OperatingStateSource.Configuration : OperatingStateSource.Fleet,
    Reason = "r",
    Actor = "a",
    RequestId = requestId,
    FleetSequence = sequence,
    EffectiveCapabilities = [],
  };

  [Test]
  public async Task FleetView_KeepsTheNewestReport_EveryRequestAndAnswer_AndIgnoresFenceEventsAsync(CancellationToken cancellationToken) {
    var store = _store();
    var view = new OperatingFleetState(store);
    var t0 = DateTimeOffset.UnixEpoch.AddYears(56);
    var billing1 = Guid.Parse("00000000-0000-4000-8000-000000000001");
    var billing2 = Guid.Parse("00000000-0000-4000-8000-000000000002");
    var orders = Guid.Parse("00000000-0000-4000-8000-000000000003");
    var requestId = Guid.NewGuid();

    // An answer heard before its request.
    await store.RecordAsync(new OperatingModeChangeRejected {
      StreamId = OperatingModeEventStreams.For("orders"),
      Service = "orders",
      Instance = orders,
      OccurredAt = t0,
      RequestId = requestId,
      FleetSequence = 10,
      Kind = OperatingModeRejectionKind.Unauthorized,
      Reason = "no",
    }, cancellationToken);
    var early = await store.ReadRequestAsync(requestId, cancellationToken);
    await Assert.That(early!.FleetSequence).IsEqualTo(long.MaxValue);
    await Assert.That(early.Services).IsNull();

    await store.RecordAsync(_changed("billing", billing1, OperatingModes.NORMAL, t0), cancellationToken);
    await store.RecordAsync(_changed("billing", billing2, OperatingModes.NORMAL, t0), cancellationToken);
    await store.RecordAsync(_changed("orders", orders, OperatingModes.NORMAL, t0), cancellationToken);
    await store.RecordAsync(new OperatingModeChangeRequested {
      StreamId = OperatingModeEventStreams.For("billing"),
      Service = "billing",
      Instance = billing1,
      OccurredAt = t0,
      RequestId = requestId,
      TargetMode = OperatingModes.ISOLATED,
      Actor = "a",
      Reason = "r",
      FleetSequence = 10,
      Services = ["billing", "orders"],
    }, cancellationToken);
    await store.RecordAsync(_changed("billing", billing1, OperatingModes.ISOLATED, t0.AddMinutes(1), requestId, 10), cancellationToken);
    // An older report changes nothing.
    await store.RecordAsync(_changed("billing", billing1, OperatingModes.NORMAL, t0.AddSeconds(30)), cancellationToken);
    // A later report of the same mode keeps its since.
    await store.RecordAsync(_changed("billing", billing1, OperatingModes.ISOLATED, t0.AddMinutes(2), requestId, 10), cancellationToken);
    await store.RecordAsync(new EnvironmentRebound {
      StreamId = Guid.Empty,
      Service = "billing",
      Instance = billing1,
      OccurredAt = t0,
      FromBinding = Guid.Empty,
      ToBinding = Guid.Empty,
      Actor = "a",
      Reason = "r",
    }, cancellationToken);

    var instances = (await view.GetAsync(cancellationToken)).Instances;
    await Assert.That(instances.Select(i => i.InstanceId)).IsEquivalentTo([billing1, billing2, orders], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var first = instances[0];
    await Assert.That(first.Mode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(first.Since).IsEqualTo(t0.AddMinutes(1));
    await Assert.That(first.ReportedAt).IsEqualTo(t0.AddMinutes(2));
    await Assert.That(first.Source).IsEqualTo(OperatingStateSource.Fleet);
    await Assert.That(first.LastRequestId).IsEqualTo(requestId);
    await Assert.That(first.FleetSequence).IsEqualTo(10);
    await Assert.That(instances[1].LastRequestId).IsNull();

    var request = await store.ReadRequestAsync(requestId, cancellationToken);
    await Assert.That(request!.FleetSequence).IsEqualTo(10);
    await Assert.That(request.TargetMode).IsEqualTo(OperatingModes.ISOLATED);
    await Assert.That(request.Services).IsEquivalentTo(["billing", "orders"]);
    await Assert.That(request.Answers).Count().IsEqualTo(2);
    var unscoped = Guid.NewGuid();
    await store.RecordAsync(new OperatingModeChangeRequested {
      StreamId = OperatingModeEventStreams.For("billing"),
      Service = "billing",
      Instance = billing1,
      OccurredAt = t0,
      RequestId = unscoped,
      TargetMode = OperatingModes.READ_ONLY,
      Actor = "a",
      Reason = "r",
      FleetSequence = 11,
    }, cancellationToken);
    await Assert.That((await store.ReadRequestAsync(unscoped, cancellationToken))!.Services).IsNull();
    var stragglers = await view.StragglersAsync(requestId, cancellationToken);
    await Assert.That(stragglers.Single().InstanceId).IsEqualTo(billing2);
    await Assert.That(await store.ReadRequestAsync(Guid.NewGuid(), cancellationToken)).IsNull();
    await Assert.That(async () => await store.RecordAsync(null!, cancellationToken)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.WriteFleetAsync(null!, "x", null, cancellationToken)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DryRunLedger_AppendsEachEntry_WithNoPayloadAsync(CancellationToken cancellationToken) {
    var ledger = new PgDryRunLedger(_store(), NullLogger<PgDryRunLedger>.Instance);
    var written = new TaskCompletionSource<(int Count, Exception? Failure)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var total = 0;
    ledger.BatchWritten += (count, failure) => {
      if (failure is not null) {
        written.TrySetResult((count, failure));
      } else if (Interlocked.Add(ref total, count) == 2) {
        written.TrySetResult((2, null));
      }
    };
    var at = DateTimeOffset.UnixEpoch.AddYears(56);

    ledger.Record(new DryRunEntry("billing.email", "smtp", CapabilityOutcome.Suppress, "tenant-1", "billing", Guid.Empty, OperatingModes.ISOLATED, at));
    ledger.Record(new DryRunEntry("billing.email", "smtp", CapabilityOutcome.Allowlist, null, "billing", Guid.Empty, OperatingModes.ISOLATED, at));
    var (count, failure) = await written.Task;
    await ledger.DisposeAsync();

    await Assert.That(failure).IsNull();
    await Assert.That(count).IsEqualTo(2);
    await Assert.That(await _countAsync(
      "SELECT count(*) FROM wh_operating_dry_run_ledger WHERE capability = 'billing.email' AND target = 'smtp' AND mode = 'Isolated'", cancellationToken))
      .IsEqualTo(2);
    await Assert.That(await _countAsync("SELECT count(*) FROM wh_operating_dry_run_ledger WHERE tenant = 'tenant-1' AND outcome = 'Suppress'", cancellationToken))
      .IsEqualTo(1);
    await Assert.That(() => ledger.Record(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task DryRunLedger_AnEntryThatCannotBeWritten_IsLogged_AndDisposingWithNothingQueuedCompletesAsync(CancellationToken cancellationToken) {
    var unreachable = new PgOperatingStateStore(Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(),
      new DriverConnectionStringFallback("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1"));
    var ledger = new PgDryRunLedger(unreachable, NullLogger<PgDryRunLedger>.Instance);
    var failed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
    ledger.BatchWritten += (_, failure) => failed.TrySetResult(failure);

    ledger.Record(new DryRunEntry("billing.email", "smtp", CapabilityOutcome.Suppress, null, "billing", Guid.Empty, OperatingModes.ISOLATED,
      DateTimeOffset.UnixEpoch));

    await Assert.That(await failed.Task).IsNotNull();
    await ledger.DisposeAsync();
    await new PgDryRunLedger(_store(), NullLogger<PgDryRunLedger>.Instance).DisposeAsync();
    await Assert.That(() => new PgDryRunLedger(null!, NullLogger<PgDryRunLedger>.Instance)).Throws<ArgumentNullException>();
    await Assert.That(() => new PgDryRunLedger(_store(), null!)).Throws<ArgumentNullException>();
  }
}
