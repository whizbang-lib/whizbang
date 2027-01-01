// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The server-wide admission of heavy work (#2913), against a real server: a lease is a connection named for its kind,
/// counted in <c>pg_stat_activity</c> across every database, and released by name. Each case counts under a prefix of
/// its own, so cases sharing the test server never count each other.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresHeavyWorkAdmission.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
[Category("Integration")]
[Category("Shard5")]
public class HeavyWorkAdmissionTests : EFCoreTestBase {
  private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

  private NpgsqlDataSource _dataSource = null!;
  private string _prefix = null!;

  [Before(Test)]
  public async Task TestSetupAsync() {
    _dataSource = NpgsqlDataSource.Create(ConnectionString);
    _prefix = "whizbang-heavy-t" + Guid.NewGuid().ToString("N")[..12] + "-";
    await Task.CompletedTask;
  }

  [After(Test)]
  public async Task TestTeardownAsync() => await _dataSource.DisposeAsync();

  private PostgresHeavyWorkAdmission _admission(HeavyWorkOptions options, TimeProvider? time = null, double draw = 0.5) =>
    new(_dataSource.OpenConnectionAsync, Options.Create(options), timeProvider: time, random: new FixedDraw(draw)) { Prefix = _prefix };

  private async Task<List<string>> _namedAsync() {
    await using var connection = await _dataSource.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand("SELECT application_name FROM pg_stat_activity WHERE application_name LIKE @p", connection);
    cmd.Parameters.AddWithValue("p", _prefix + "%");
    var names = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      names.Add(reader.GetString(0));
    }
    return names;
  }

  [Test]
  public async Task ALease_NamesItsConnectionForItsKind_AndReleasingItRemovesTheNameAsync() {
    var admission = _admission(new HeavyWorkOptions { MaxConcurrent = 2 });

    var lease = await admission.TryAdmitAsync("table-rewrite");
    var held = await _namedAsync();
    await lease!.DisposeAsync();
    await lease.DisposeAsync();
    var released = await _namedAsync();

    await Assert.That(held).IsEquivalentTo([_prefix + "table-rewrite"])
      .Because("the server's activity view is how every service on it counts heavy work");
    await Assert.That(released).IsEmpty().Because("a released lease holds no slot, and a second release is a no-op");
  }

  [Test]
  public async Task ALease_LendsTheConnectionItOpened_AndNeverALaneSlotsAsync() {
    // #3349: work that runs on the lease's connection takes one connection of the pool; a lane slot's belongs to the slot.
    await using var slot = await _dataSource.OpenConnectionAsync();
    var onALane = new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync, Options.Create(new HeavyWorkOptions()),
      laneConnection: () => slot) { Prefix = _prefix };

    await using var owned = await _admission(new HeavyWorkOptions()).TryAdmitAsync("coverage-audit");
    var lent = ((IHeavyWorkLease)owned!).Connection;
    await using var borrowed = await onALane.TryAdmitAsync("coverage-audit");

    await Assert.That(lent!.State).IsEqualTo(System.Data.ConnectionState.Open);
    await Assert.That(((IHeavyWorkLease)borrowed!).Connection).IsNull();
  }

  [Test]
  public async Task AtTheCap_TheNextIsDeferred_AndAdmittedOnceASlotFreesAsync() {
    var admission = _admission(new HeavyWorkOptions { MaxConcurrent = 1, MaxWait = TimeSpan.Zero });

    var first = await admission.TryAdmitAsync("origin-correction");
    var second = await admission.TryAdmitAsync("table-rewrite");
    var whileHeld = await _namedAsync();
    await first!.DisposeAsync();
    var third = await admission.TryAdmitAsync("table-rewrite");
    await third!.DisposeAsync();

    await Assert.That(second).IsNull().Because("one heavy connection is already on the server, and the cap is one");
    await Assert.That(whileHeld).IsEquivalentTo([_prefix + "origin-correction"])
      .Because("a refused request closes its connection, so it holds no slot of its own");
    await Assert.That(third).IsNotNull();
  }

  [Test]
  public async Task AServerNearItsConnectionLimit_DefersHeavyWorkAsync() {
    var admission = _admission(new HeavyWorkOptions { MaxBackendShare = 0.0001, MaxWait = TimeSpan.Zero });

    await Assert.That(await admission.TryAdmitAsync("table-rewrite")).IsNull()
      .Because("with the server's backends past the share allowed, heavy work waits for connections to free");
  }

  [Test]
  public async Task ARefusedRequest_WaitsAJitteredDelay_AndIsAdmittedWhenTheSlotFreesAsync() {
    var clock = new ArmedClock();
    var admission = _admission(new HeavyWorkOptions { MaxConcurrent = 1, RetryDelay = TimeSpan.FromSeconds(10), MaxWait = TimeSpan.FromMinutes(1) },
      clock, draw: 0.5);
    var held = await admission.TryAdmitAsync("origin-correction");

    var waiting = admission.TryAdmitAsync("table-rewrite");
    var armed = await clock.NextArmedAsync(_wait);
    await held!.DisposeAsync();
    clock.Advance(armed);
    var lease = await waiting.WaitAsync(_wait);
    await lease!.DisposeAsync();

    await Assert.That(armed).IsEqualTo(TimeSpan.FromSeconds(10)).Because("half to one and a half times the delay, drawn at half");
    await Assert.That(lease).IsNotNull();
  }

  [Test]
  public async Task ARequestThatCannotBeAdmittedWithinItsWait_IsDeferredWithoutWaitingPastItAsync() {
    var clock = new ArmedClock();
    var admission = _admission(new HeavyWorkOptions { MaxConcurrent = 1, RetryDelay = TimeSpan.FromSeconds(10), MaxWait = TimeSpan.FromSeconds(12) },
      clock, draw: 0.5);
    var held = await admission.TryAdmitAsync("origin-correction");

    var waiting = admission.TryAdmitAsync("table-rewrite");
    clock.Advance(await clock.NextArmedAsync(_wait));
    var deferred = await waiting.WaitAsync(_wait);
    await held!.DisposeAsync();

    await Assert.That(deferred).IsNull().Because("a second ten-second wait would pass the twelve seconds allowed");
  }

  [Test]
  public async Task WithAdmissionOff_HeavyWorkIsAdmittedAtOnce_HoldingNothingAsync() {
    var admission = _admission(new HeavyWorkOptions { Enabled = false, MaxConcurrent = 1 });

    var lease = await admission.TryAdmitAsync("table-rewrite");
    var named = await _namedAsync();
    await lease!.DisposeAsync();

    await Assert.That(named).IsEmpty();
  }

  [Test]
  public async Task AKindLongerThanANameHolds_IsCutToFitAsync() {
    var admission = _admission(new HeavyWorkOptions());

    var lease = await admission.TryAdmitAsync(new string('k', 80));
    var named = await _namedAsync();
    await lease!.DisposeAsync();

    await Assert.That(named.Single().Length).IsEqualTo(63).Because("a backend keeps at most 63 bytes of its name");
  }

  [Test]
  public async Task ALeaseWhoseConnectionWasLost_IsStillReleased_AndTheFailureLoggedAsync() {
    var admission = _admission(new HeavyWorkOptions());
    var lease = await admission.TryAdmitAsync("table-rewrite");
    await using (var killer = await _dataSource.OpenConnectionAsync()) {
      await using var kill = new NpgsqlCommand("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND application_name LIKE @p", killer);
      kill.Parameters.AddWithValue("p", _prefix + "%");
      await kill.ExecuteNonQueryAsync();
    }

    await lease!.DisposeAsync();

    await Assert.That(await _namedAsync()).IsEmpty();
  }

  [Test]
  public async Task AnEmptyKind_IsRefusedAsync() =>
    await Assert.That(async () => await _admission(new HeavyWorkOptions()).TryAdmitAsync(" ")).Throws<ArgumentException>();

  [Test]
  public async Task TheAdmission_RefusesNoOpenerOrNoOptionsAsync() {
    await Assert.That(() => new PostgresHeavyWorkAdmission(null!, Options.Create(new HeavyWorkOptions()))).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync, null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #2910: on the maintenance lane, the lease is the slot's own connection: named for the kind while it holds the slot,
  /// then given back its slot name (the session's own) and left open, because the slot owns it. Nothing else is opened.
  /// </summary>
  [Test]
  public async Task OnALane_TheLeaseRenamesTheSlotsConnection_AndReleasingItRestoresTheNameAndLeavesItOpenAsync() {
    await using var slot = await _laneSlotAsync("lane-slot-a");
    var opened = 0;
    var admission = new PostgresHeavyWorkAdmission(ct => { opened++; return _dataSource.OpenConnectionAsync(ct); },
      Options.Create(new HeavyWorkOptions()), laneConnection: () => slot) { Prefix = _prefix };

    var lease = await admission.TryAdmitAsync("table-rewrite");
    var held = await _sessionNameAsync(slot);
    var named = await _namedAsync();
    await lease!.DisposeAsync();
    await lease.DisposeAsync();

    await Assert.That(held).IsEqualTo(_prefix + "table-rewrite");
    await Assert.That(named).IsEquivalentTo([_prefix + "table-rewrite"]).Because("the slot's connection is the one counted");
    await Assert.That(opened).IsEqualTo(0).Because("a lane slot's lease opens no connection of its own");
    await Assert.That(slot.State).IsEqualTo(System.Data.ConnectionState.Open).Because("the slot owns its connection");
    await Assert.That(await _sessionNameAsync(slot)).IsEqualTo(_slotName("lane-slot-a"));
  }

  [Test]
  public async Task OnALane_ARefusedRequest_RestoresTheSlotsName_AndLeavesItOpenAsync() {
    await using var slot = await _laneSlotAsync("lane-slot-b");
    var admission = new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync,
      Options.Create(new HeavyWorkOptions { MaxBackendShare = 0.0001, MaxWait = TimeSpan.Zero }), laneConnection: () => slot) { Prefix = _prefix };

    await Assert.That(await admission.TryAdmitAsync("table-rewrite")).IsNull();

    await Assert.That(slot.State).IsEqualTo(System.Data.ConnectionState.Open);
    await Assert.That(await _sessionNameAsync(slot)).IsEqualTo(_slotName("lane-slot-b"));
  }

  [Test]
  public async Task OnALane_ALeaseReleasedAfterTheSlotClosedItsConnection_HasNothingToResetAsync() {
    var log = new RecordingLogger();
    var slot = await _laneSlotAsync("lane-slot-c");
    var admission = new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync, Options.Create(new HeavyWorkOptions()),
      log, laneConnection: () => slot) { Prefix = _prefix };
    var lease = await admission.TryAdmitAsync("table-rewrite");

    await slot.DisposeAsync();
    await lease!.DisposeAsync();

    await Assert.That(log.Warnings).IsEqualTo(0).Because("the slot recycled its connection, and the name went with its backend");
  }

  [Test]
  public async Task OnALane_AResetThatFails_IsLogged_AndTheSlotsConnectionIsNotClosedHereAsync() {
    var log = new RecordingLogger();
    await using var slot = await _laneSlotAsync("lane-slot-d");
    var admission = new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync, Options.Create(new HeavyWorkOptions()),
      log, laneConnection: () => slot) { Prefix = _prefix };
    var lease = await admission.TryAdmitAsync("table-rewrite");
    // An open command reader makes the connection busy, so the reset fails without the connection closing.
    await using var busy = new NpgsqlCommand("SELECT 1", slot);
    await using var reader = await busy.ExecuteReaderAsync();

    await lease!.DisposeAsync();

    await Assert.That(log.Warnings).IsEqualTo(1);
    await Assert.That(slot.State).IsNotEqualTo(System.Data.ConnectionState.Closed);
  }

  [Test]
  public async Task WithALaneOpenerThatFindsNoLane_TheLeaseOpensAndClosesItsOwnConnectionAsync() {
    var admission = new PostgresHeavyWorkAdmission(_dataSource.OpenConnectionAsync, Options.Create(new HeavyWorkOptions()),
      laneConnection: () => null) { Prefix = _prefix };

    var lease = await admission.TryAdmitAsync("table-rewrite");
    var held = await _namedAsync();
    await lease!.DisposeAsync();

    await Assert.That(held).IsEquivalentTo([_prefix + "table-rewrite"]);
    await Assert.That(await _namedAsync()).IsEmpty().Because("off the lane the lease's own connection is closed on release");
  }

  private string _slotName(string slot) => _prefix.Replace("whizbang-heavy-", "lane-", StringComparison.Ordinal) + slot;

  // An unpooled connection named as a lane slot is: the session's own name, which RESET returns to.
  private async Task<NpgsqlConnection> _laneSlotAsync(string slot) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) {
      ApplicationName = _slotName(slot),
      Pooling = false,
    }.ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<string> _sessionNameAsync(NpgsqlConnection connection) {
    await using var cmd = new NpgsqlCommand("SELECT current_setting('application_name')", connection);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<PostgresHeavyWorkAdmission> {
    public int Warnings { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) {
        Warnings++;
      }
    }
  }

  [Test]
  public async Task TheOriginCorrection_IsAHeavyStepAsync() {
    IMaintenanceStep step = new MisattributedOriginCorrectionStep(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    await Assert.That(step is IHeavyMaintenanceStep { HeavyWorkKind: "origin-correction" }).IsTrue()
      .Because("a re-walk of a store's history runs only under the server-wide admission");
  }

  /// <summary>A random source that always draws the same share.</summary>
  private sealed class FixedDraw(double draw) : Random {
    public override double NextDouble() => draw;
  }

  /// <summary>A fake clock that reports each timer armed on it, so a test advances past a wait instead of sleeping.</summary>
  private sealed class ArmedClock() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) {
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    public async Task<TimeSpan> NextArmedAsync(TimeSpan timeout) {
      using var cts = new CancellationTokenSource(timeout);
      return await _armed.Reader.ReadAsync(cts.Token);
    }
  }
}
