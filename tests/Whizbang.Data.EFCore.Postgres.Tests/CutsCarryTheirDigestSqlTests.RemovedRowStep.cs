// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3074: the doubled-bucket repair step also carries the removed-row work, a bounded number of groups per cycle
/// (<see cref="RemovedRowGiveBack"/>): the walk that checks every group once, the give-back of the events the bucket
/// repair recorded, the rebuild from the archive of a group the give-back cannot decide, and the report of every group
/// whose removed counts have no event behind them. Each outcome is counted and each finding gauged and reported once.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/RemovedRowGiveBack.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DoubledDigestBucketRepairMaintenanceStep.cs</code-under-test>
public partial class CutsCarryTheirDigestSqlTests {
  [Test]
  public async Task TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync() {
    await using var conn = await _openAsync();
    var (decidable, undecidable, unbalanced, truncated) =
      ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    // A group the give-back decides: its restored events' removal sits at -1, and nothing else does.
    var restoredA = (Guid)TrackedGuid.New();
    var ghostsA = await _receiveUnpositionedAsync(conn, decidable, restoredA, 2);
    await _archiveAsync(conn, restoredA, null);
    // A group it cannot decide: an archived event cut with its position shares the epoch the restored event's position names.
    var (restoredB, positionedB) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var ghostB = await _receiveUnpositionedAsync(conn, undecidable, restoredB, 1);
    _ = await _receiveAsync(conn, undecidable, positionedB, 1);
    await _archiveAsync(conn, restoredB, null);
    await _archiveAsync(conn, positionedB, null);
    var epochZeroB = await _removedRowAsync(conn, undecidable, 0);
    await _rollOffAsync(conn, restoredA, restoredB, positionedB);
    await _restoreUnderTheLegacyUncarryAsync(conn, restoredA);
    await _restoreUnderTheLegacyUncarryAsync(conn, restoredB);
    await _positionAsync(conn, ghostsA, [3, 4]);
    await _positionAsync(conn, ghostB, [5]);
    // A group whose removed row no carried part stands behind.
    _ = await _receiveAsync(conn, unbalanced, (Guid)TrackedGuid.New(), 1);
    await _executeAsync(conn, """
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      VALUES (@o, '', @t, 0, 11, 13, 3, NOW())
      """, ("o", unbalanced), ("t", TYPE));
    // A group queued for the rebuild whose carried part no archive holds: a truncated prefix.
    var prefix = (Guid)TrackedGuid.New();
    _ = await _receiveAtAsync(conn, truncated, prefix, 2, from: 41);
    await _sealAsync(conn, width: WIDTH);
    if (await _truncateAsync(conn, prefix, 1) != "truncated") {
      throw new InvalidOperationException("the setup's truncation did not run");
    }
    await _executeAsync(conn, "INSERT INTO wh_removed_rebuilds (origin_service_id, scope_tenant, event_type, queued_at) VALUES (@o, '', @t, NOW())",
      ("o", truncated), ("t", TYPE));
    await _upgradeAsync(conn);
    await _executeAsync(conn, """
      UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'removed_row_check_version';
      UPDATE wh_settings SET setting_value = '[]' WHERE setting_key = 'removed_row_check_cursor';
      DELETE FROM wh_removed_row_findings;
      """);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var outcomes = new List<(long Value, string? Tag)>();
    var findings = new List<(long Value, string? Tag)>();
    using var listener = _listenRemoved(factory, outcomes, findings);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var context = CreateDbContext();
    var services = new ServiceCollection().AddSingleton(context).AddSingleton(metrics)
      .AddSingleton(Options.Create(new StreamIntegrityOptions { DoubledDigestBucketRepair = { GroupsPerCycle = 1000 } }));
    await using var provider = services.BuildServiceProvider();
    var logger = new StepLogger();
    var step = new DoubledDigestBucketRepairMaintenanceStep(typeof(WorkCoordinationDbContext), logger);

    await step.RunAsync(provider, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That((await _removedRowAsync(conn, decidable, -1)).Count).IsEqualTo(0L)
      .Because("the decidable group's restored events are given back from epoch -1, where their cut put them");
    await Assert.That((await _removedRowAsync(conn, undecidable, -1)).Count).IsEqualTo(0L)
      .Because("the group the give-back could not decide is rebuilt from the archive in the same cycle");
    await Assert.That(await _removedRowAsync(conn, undecidable, 0)).IsEqualTo(epochZeroB);
    await Assert.That(outcomes).IsEquivalentTo(new (long, string?)[] { (1L, "given-back"), (1L, "undecided"), (1L, "rebuilt"), (1L, "refused") });
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(truncated.ToString(), StringComparison.Ordinal)
        && e.Message.Contains("not rebuilt", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("a rebuild that does not verify is reported, and nothing is written");
    await Assert.That(findings).Contains((1L, "unbalanced")).Because("the group with a removed row no carried part explains is gauged");
    await Assert.That(findings).Contains((0L, "held-live"));
    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(unbalanced.ToString(), StringComparison.Ordinal)).ToList();
    await Assert.That(warnings.Count).IsEqualTo(1).Because("each finding is reported, naming its group and shape");
    await Assert.That(warnings[0].Message).Contains("unbalanced");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains(decidable.ToString(), StringComparison.Ordinal)
        && e.Message.Contains("given back", StringComparison.Ordinal))).IsEqualTo(1);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains(undecidable.ToString(), StringComparison.Ordinal)
        && e.Message.Contains("rebuilt", StringComparison.Ordinal))).IsEqualTo(1);

    await step.RunAsync(provider, CancellationToken.None);

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(unbalanced.ToString(), StringComparison.Ordinal)))
      .IsEqualTo(1).Because("a finding is reported once, not every cycle");
  }

  [Test]
  public async Task TheRemovedRowDriver_RefusesWhatItCannotRunAsync() {
    await using var conn = await _openAsync();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(null!, "\"public\"", 1, null, null, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(conn, " ", 1, null, null, CancellationToken.None))
      .Throws<ArgumentException>();
    await Assert.That(async () => await RemovedRowGiveBack.RunAsync(conn, "\"public\"", 0, null, null, CancellationToken.None))
      .Throws<ArgumentOutOfRangeException>();
  }

  private static MeterListener _listenRemoved(IMeterFactory factory, List<(long, string?)> outcomes, List<(long, string?)> findings) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name.StartsWith("whizbang.stream_integrity.removed_row", StringComparison.Ordinal)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
      string? tag = null;
      foreach (var t in tags) {
        if (t.Key is "outcome" or "shape") {
          tag = t.Value?.ToString();
        }
      }
      if (instrument.Name == "whizbang.stream_integrity.removed_row_give_backs") {
        if (value != 0) {
          outcomes.Add((value, tag));
        }
      } else {
        findings.Add((value, tag));
      }
    });
    listener.Start();
    return listener;
  }
}
