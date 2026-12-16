// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The comparison of recorded collective applies with today's code and defaults (#3028 addendum A.5, bounds rows 13 and
/// 14): the driver renders the same fingerprints the apply recorded; a replay compares each apply once per process and
/// reports options at Information, a predicate at Warning and setters at Warning with "rebuild advised"; the startup drift
/// report names a changed handler or default once, with a capped count.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard13")]
public class CollectiveFingerprintTests {
  private static readonly string[] _optionsOnly = ["options"];
  private static readonly string[] _predicateAndSetters = ["predicate", "setters"];

  private static void _metrics(IServiceCollection services) =>
    services.AddMetrics().AddSingleton<WhizbangMetrics>().AddSingleton<PerspectiveMetrics>();

  [Test]
  public async Task TheRenderedFingerprints_EqualTheOnesTheApplyRecordedAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(1);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var id = await h.AppendCollectiveAsync(bonus);
    await h.ApplyAsync(id);
    await using var scope = h.Services.CreateAsyncScope();
    var entry = scope.ServiceProvider.GetCollectiveApplyEntries().Single(e => e.EntryKey == StampEntryKeys.BONUS);
    var session = scope.ServiceProvider.GetRequiredService<ICollectiveSessionAccessor>().GetSession(scope.ServiceProvider);

    var rendered = await scope.ServiceProvider.GetRequiredService<ICollectiveDispatcher>().FingerprintAsync(entry, bonus, session);

    await Assert.That(rendered).IsNotNull();
    await Assert.That(rendered!.Predicate).IsEquivalentTo(await _recordedAsync(h, id, "predicate_fp"));
    await Assert.That(rendered.Setters).IsEquivalentTo(await _recordedAsync(h, id, "setters_fp"));
    await Assert.That(rows.Length).IsEqualTo(1);
  }

  [Test]
  public async Task TheEFCoreExecutor_RendersNothing_ForAnotherDriversSession_OrAHandlerThatReturnsNoSpecAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    await using var scope = h.Services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 1m };
    var entry = scope.ServiceProvider.GetCollectiveApplyEntries().Single(e => e.EntryKey == StampEntryKeys.BONUS);
    var noSpec = entry with { Invoker = static (_, _, _) => "not a spec" };
    var executor = new Whizbang.Data.EFCore.Postgres.Collective.EFCoreCollectiveEventExecutor<StampAccount>();
    var handler = scope.ServiceProvider.GetRequiredService<StampCollectiveHandlers>();
    var resolver = new TenantCollectiveScopeResolver();

    await Assert.That(await executor.FingerprintAsync(entry, handler, bonus, resolver, new object())).IsNull()
      .Because("a session of another driver is not this executor's to render with");
    await Assert.That(await executor.FingerprintAsync(noSpec, handler, bonus, resolver, context)).IsNull();
    await Assert.That(await executor.FingerprintAsync(entry, handler, bonus, resolver, context)).IsNotNull();
    await Assert.That(async () => await Whizbang.Data.EFCore.Postgres.Collective.CollectiveEventApplier<StampAccount>.FingerprintAsync(
      null!, handler, bonus, resolver, context)).Throws<ArgumentNullException>();
    await Assert.That(async () => await Whizbang.Data.EFCore.Postgres.Collective.EFCoreCollectiveAdapter<StampAccount>.FingerprintsAsync(
      context, null!, _ => true, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheDriftReportAndTheRegistration_TakeTheBuiltInDefaults_WhenTheHostRegistersNoneAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var connectionString = h.ConnectionString;
    await using var bare = new ServiceCollection()
      .AddSingleton(new Whizbang.Data.Postgres.PostgresArchiveConnection(async ct => {
        var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, Schema: null))
      .AddCollectiveRecapture()
      .BuildServiceProvider();

    var drifts = await CollectiveDriftReportStep.FromServices(bare).ReportAsync(bare, CancellationToken.None);

    await Assert.That(drifts).IsEmpty();
    await Assert.That(await h.ScalarAsync<string>("SELECT fingerprint FROM wh_collective_handler_fingerprints WHERE entry_key = ''"))
      .IsEqualTo(CollectiveDriftReportStep.DefaultsFingerprint(CollectiveDefaults.BuiltIn()));
    await Assert.That(bare.GetService<CollectiveFingerprintChecks>()).IsNotNull();
  }

  [Test]
  public async Task ARebuildOfManyRows_ComparesEachApplyOnceAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m }));
    await h.ReconfigureAsync(s => {
      _metrics(s);
      s.AddCollectiveDefaults(d => d.ArchivedRows = AbsentRowTreatment.Skip);
    });
    using var mismatches = new KindsListener(h);

    foreach (var row in rows) {
      await h.RebuildAsync(row);
    }

    await Assert.That(mismatches.Kinds).IsEquivalentTo(_optionsOnly)
      .Because("the changed default is reported once for the apply, not once for each of its three rows");
    await Assert.That(await h.FieldAsync(rows[2], "Bonus")).IsEqualTo("10").Because("a mismatch changes no result");
  }

  [Test]
  [Arguments(0, 6)]
  [Arguments(1, 6)]
  [Arguments(65536, 2)]
  public async Task TheMemory_ComparesOncePerApply_UpToItsCapacityAsync(int capacity, int expected) {
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(3);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m }));
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 1m }));
    await h.ReconfigureAsync(s => {
      _metrics(s);
      s.AddCollectiveDefaults(d => {
        d.ArchivedRows = AbsentRowTreatment.Skip;
        d.FingerprintCheckCapacity = capacity;
      });
    });
    using var mismatches = new KindsListener(h);

    foreach (var row in rows) {
      await h.RebuildAsync(row);
    }

    await Assert.That(mismatches.Kinds.Count).IsEqualTo(expected)
      .Because("zero remembers nothing, one forgets each apply when it meets the next, and room for both compares each once");
  }

  [Test]
  public async Task APredicateChange_IsAWarning_AndASettersChange_IsReportedRebuildAdvisedAsync() {
    var log = new WarningLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddScoped<FingerprintMarkHandler>());
    var (rows, _) = await h.OpenRowsInIdOrderAsync(1);
    await h.FoldAsync(rows[0], await h.AppendAsync(rows[0], new StampPrioritySet(rows[0], "High")));
    StampRelease.FlagPriority = "High";
    FingerprintRelease.Mark = "a";
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampFlagByPriority { Scope = CollectiveHarness.Scope() }));
    await h.ApplyAsync(await h.AppendCollectiveAsync(new FingerprintMark { Scope = CollectiveHarness.Scope() }));
    await h.ReconfigureAsync(s => {
      _metrics(s);
      s.AddScoped<FingerprintMarkHandler>();
      s.AddSingleton<ILoggerProvider>(log);
    });
    using var mismatches = new KindsListener(h);
    StampRelease.FlagPriority = "Low";
    FingerprintRelease.Mark = "b";

    await h.RebuildAsync(rows[0]);

    await Assert.That(mismatches.Kinds.Order(StringComparer.Ordinal)).IsEquivalentTo(_predicateAndSetters);
    await Assert.That(log.Lines.Count(l => l.Contains("no longer renders", StringComparison.Ordinal))).IsEqualTo(2);
    await Assert.That(log.Lines.Any(l => l.Contains("Rebuild advised", StringComparison.Ordinal))).IsTrue();
    await Assert.That(await h.FieldAsync(rows[0], "Flagged")).IsEqualTo("true").Because("the recorded decision stands");
  }

  [Test]
  public async Task AComparisonThatThrows_IsLogged_AndTheReplayGoesOnAsync() {
    var log = new WarningLog();
    await using var h = await CollectiveHarness.CreateAsync();
    var (rows, _) = await h.OpenRowsInIdOrderAsync(1);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m }));
    await h.ReconfigureAsync(s => {
      s.AddSingleton<ILoggerProvider>(log);
      s.AddSingleton<ICollectiveDispatcher, ThrowingFingerprints>();
    });

    await h.RebuildAsync(rows[0]);

    await Assert.That(log.Lines.Any(l => l.Contains("Could not compare", StringComparison.Ordinal))).IsTrue();
    await Assert.That(await h.FieldAsync(rows[0], "Bonus")).IsEqualTo("10");
  }

  [Test]
  public async Task AChangedHandler_IsReportedOnce_WithACappedCountAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveDefaults(d => d.DriftReportCountCap = 1));
    _ = await h.OpenRowsInIdOrderAsync(1);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 1m }));
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 2m }));

    var first = await _reportAsync(h);
    await h.ExecuteAsync("UPDATE wh_collective_handler_fingerprints SET fingerprint = 'earlier' WHERE entry_key = @k", ("k", StampEntryKeys.BONUS));
    var changed = await _reportAsync(h);
    var again = await _reportAsync(h);

    await Assert.That(first).IsEmpty().Because("the first sight of a handler is stored, not reported");
    CollectiveDrift[] capped = [new CollectiveDrift(StampEntryKeys.BONUS, 1, AtLeast: true)];
    await Assert.That(changed).IsEquivalentTo(capped)
      .Because("two applies, counted up to the cap of one");
    await Assert.That(again).IsEmpty().Because("the change is reported once");
  }

  [Test]
  public async Task AChangedDefault_IsReportedOnce_WithAnExactCountUnderTheCap_ThroughTheMaintenanceStepAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    _ = await h.OpenRowsInIdOrderAsync(1);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 1m }));
    _ = await _reportAsync(h);
    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.SoftDeletedRows = SoftDeletedRowTreatment.Skip));
    await using var scope = h.Services.CreateAsyncScope();
    var step = (CollectiveDriftReportStep)scope.ServiceProvider.GetServices<IMaintenanceStep>().Single(s => s.Name == "collective-drift-report");

    await step.RunAsync(new MaintenanceRunContext {
      Services = scope.ServiceProvider,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = DateTimeOffset.UnixEpoch,
    });

    await Assert.That(await h.ScalarAsync<string>("SELECT fingerprint FROM wh_collective_handler_fingerprints WHERE entry_key = ''"))
      .IsEqualTo(CollectiveDriftReportStep.DefaultsFingerprint(new CollectiveDefaults { SoftDeletedRows = SoftDeletedRowTreatment.Skip }));
    await Assert.That(await _reportAsync(h)).IsEmpty();
    await Assert.That(CollectiveDriftReportStep.DefaultsFingerprint(new CollectiveDefaults { BatchSize = 3 }))
      .IsEqualTo(CollectiveDriftReportStep.DefaultsFingerprint(CollectiveDefaults.BuiltIn())).Because("a batch size changes no result");
  }

  [Test]
  public async Task AChangedDefault_CountsEveryApplyThatRecordedOptionsAsync() {
    await using var h = await CollectiveHarness.CreateAsync();
    _ = await h.OpenRowsInIdOrderAsync(1);
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 1m }));
    await h.ApplyAsync(await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 1m }));
    _ = await _reportAsync(h);
    await h.ReconfigureAsync(s => s.AddCollectiveDefaults(d => d.EvictedRows = AbsentRowTreatment.Skip));

    var changed = await _reportAsync(h);

    CollectiveDrift[] exact = [new CollectiveDrift(CollectiveDriftReportStep.DEFAULTS_KEY, 3, AtLeast: false)];
    await Assert.That(changed).IsEquivalentTo(exact)
      .Because("the bonus applies to the account and the ledger, and the reset to the account: three applies under the defaults");
  }

  [Test]
  public async Task TheDriftStep_IsMadeForAHostWithNoLogging_AndRefusesNoServicesAsync() {
    await using var noLogging = new ServiceCollection().BuildServiceProvider();

    await Assert.That(CollectiveDriftReportStep.FromServices(noLogging).Name).IsEqualTo("collective-drift-report");
    await Assert.That(() => CollectiveDriftReportStep.FromServices(null!)).Throws<ArgumentNullException>();
    var step = new CollectiveDriftReportStep(NullLogger<CollectiveDriftReportStep>.Instance);
    await Assert.That(async () => await step.RunAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.ReportAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new CollectiveDriftReportStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => CollectiveDriftReportStep.DefaultsFingerprint(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new CollectiveFingerprintChecks(-1)).Throws<ArgumentOutOfRangeException>();
  }

  private static async Task<IReadOnlyList<CollectiveDrift>> _reportAsync(CollectiveHarness h) {
    await using var scope = h.Services.CreateAsyncScope();
    return await CollectiveDriftReportStep.FromServices(scope.ServiceProvider).ReportAsync(scope.ServiceProvider, CancellationToken.None);
  }

  private static async Task<byte[]> _recordedAsync(CollectiveHarness h, Guid collectiveId, string column) =>
    (await h.ScalarAsync<byte[]>($"SELECT {column} FROM wh_collective_apply_progress WHERE event_id = @e", ("e", collectiveId)))!;

  /// <summary>One host's <c>whizbang.collective.apply.fingerprint_mismatch</c> totals by kind, read as a collector reads them.</summary>
  private sealed class KindsListener : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _totals = [];

    public KindsListener(CollectiveHarness h) {
      var counter = h.Services.GetRequiredService<PerspectiveMetrics>().CollectiveFingerprintMismatches.Instrument;
      _listener.InstrumentPublished = (instrument, listener) => {
        if (ReferenceEquals(instrument, counter)) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        foreach (var tag in tags) {
          if (tag.Key == "kind" && tag.Value is string kind && value > 0) {
            _totals[kind] = value;
          }
        }
      });
      _listener.Start();
    }

    /// <summary>The kinds counted, each as many times as its total.</summary>
    public List<string> Kinds {
      get {
        _totals.Clear();
        _listener.RecordObservableInstruments();
        return [.. _totals.SelectMany(static t => Enumerable.Repeat(t.Key, (int)t.Value))];
      }
    }

    public void Dispose() => _listener.Dispose();
  }

  /// <summary>Every line logged at Warning or above.</summary>
  private sealed class WarningLog : ILoggerProvider {
    private readonly Lock _lock = new();
    private readonly List<string> _lines = [];

    public List<string> Lines {
      get {
        lock (_lock) {
          return [.. _lines];
        }
      }
    }

    public ILogger CreateLogger(string categoryName) => new Writer(this);

    public void Dispose() { }

    private sealed class Writer(WarningLog log) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
          Func<TState, Exception?, string> formatter) {
        if (!IsEnabled(logLevel)) {
          return;
        }
        lock (log._lock) {
          log._lines.Add(formatter(state, exception));
        }
      }
    }
  }

  /// <summary>A dispatcher whose fingerprints cannot be rendered: every render throws.</summary>
  private sealed class ThrowingFingerprints : ICollectiveDispatcher {
    public Task<CollectiveDispatchResult> DispatchAsync(
        ICollectiveEvent evt, Guid collectiveEventId, object dbContextOrSession,
        Func<CancellationToken, ValueTask>? onBatchApplied = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("This dispatcher only renders fingerprints, and fails at that.");

    public Task<CollectiveSpecFingerprints?> FingerprintAsync(
        CollectiveApplyEntry entry, ICollectiveEvent evt, object dbContextOrSession, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("The rendering failed.");
  }
}

/// <summary>Sets every account's mark to the release's mark: a setter whose value a release changes.</summary>
public sealed record FingerprintMark : CollectiveEventBase;

/// <summary>The mark the running release's handler sets, flowing with the test's own calls.</summary>
public static class FingerprintRelease {
  private static readonly AsyncLocal<string?> _mark = new();

  /// <summary>The mark; "a" unless a test's release says otherwise.</summary>
  public static string Mark {
    get => _mark.Value ?? "a";
    set => _mark.Value = value;
  }
}

/// <summary>The handler of <see cref="FingerprintMark"/>.</summary>
public sealed class FingerprintMarkHandler {
  /// <summary>Sets every account's mark.</summary>
  [CollectiveApplyFor]
  public ICollectiveSpec<StampAccount> Mark(FingerprintMark e, ICollectiveQuery _) {
    var mark = FingerprintRelease.Mark;
    return new CollectiveSpec<StampAccount>(s => s.SetProperty(a => a.Marks, mark));
  }
}
