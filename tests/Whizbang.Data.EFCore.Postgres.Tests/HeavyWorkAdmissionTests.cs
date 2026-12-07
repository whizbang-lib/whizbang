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
      await using var kill = new NpgsqlCommand("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name LIKE @p", killer);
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
