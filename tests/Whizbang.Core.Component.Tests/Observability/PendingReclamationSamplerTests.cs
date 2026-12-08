// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// The sampler that reads how much storage cleanup has left to do (#2289): once per window, on the one instance that
/// takes the window, with every other instance reporting nothing, and never inside the maintenance cycle.
/// </summary>
/// <remarks>
/// Every wait is on a signal: the sample's completion, or the sampler arming its timer for the next window on a
/// fake clock, which the test then advances. Nothing sleeps.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Observability/PendingReclamationSampler.cs</code-under-test>
/// <docs>operations/observability/metrics#pending-reclamation</docs>
[Category("Core")]
[Category("Observability")]
public class PendingReclamationSamplerTests {
  private const string DEDUP = "purge_old_deduplication";
  private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

  // 00:02 into a five-minute window that started at midnight.
  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 2, 0, TimeSpan.Zero);

  private static readonly PendingReclamation _sample = new(
    new Dictionary<string, PendingRows>(StringComparer.Ordinal) { [DEDUP] = new(10_000, Capped: true) },
    new Dictionary<string, long>(StringComparer.Ordinal) { ["Shop.CartViewed"] = 7 });

  [Test]
  public async Task TheInstanceThatTakesTheWindow_ReportsTheReadingAsync() {
    var provider = new ScriptedProvider(_sample) { Database = "orders_db" };
    var options = new TableStatisticsOptions { PendingReclamationCountCap = 10_000 };
    await using var host = new SamplerHost(provider, options);

    var took = await host.StartAndWaitForSampleAsync();
    var readings = host.Read();

    await Assert.That(took).IsTrue();
    await Assert.That(provider.Requests[0]).IsEqualTo(new PendingReclamationRequest(
      "whizbang:pending-reclamation:" + _windowAfter(_start, options, "orders_db").ToString(CultureInfo.InvariantCulture), 10_000))
      .Because("every instance of the database names the window the same way, so exactly one of them gets it");
    await Assert.That(readings).Contains(("whizbang.maintenance.pending_rows", 10_000d, DEDUP));
    await Assert.That(readings).Contains(("whizbang.ephemeral.history_walk_remaining", 7d, "Shop.CartViewed"));
  }

  [Test]
  public async Task AStart_WaitsForTheDatabasesNextWindow_NotTheIntervalsMultipleAsync() {
    // #2911: windows on multiples of the interval started every database's reading at the same instant on a shared
    // server, and a start read at once. The first reading waits for this database's window, shifted by its own phase.
    var provider = new ScriptedProvider(_sample) { Database = "orders_db" };
    var options = new TableStatisticsOptions { PendingReclamationSampleInterval = TimeSpan.FromMinutes(30) };
    await using var host = new SamplerHost(provider, options);

    var next = host.NextSample();
    await host.StartAsync();
    var due = await host.Clock.NextArmedAsync(_wait);
    await Assert.That(provider.Requests).IsEmpty().Because("nothing is read before the first window");
    host.Clock.Advance(due);
    await next.WaitAsync(_wait);

    var window = _windowAfter(_start, options, "orders_db");
    var windows0 = SampleWindows.For(options.PendingReclamationSampleInterval, "orders_db", options.SampleJitter);
    var phase = windows0.PhaseTicks;
    await Assert.That(due).IsEqualTo(windows0.Next(_start, 0).Wait);
    await Assert.That(window % options.PendingReclamationSampleInterval.Ticks).IsEqualTo(phase)
      .Because("the window starts at the database's phase past a multiple of the interval");
    await Assert.That(phase).IsNotEqualTo(0L);
  }

  [Test]
  public async Task TheJitter_DelaysTheRunInsideItsWindow_AndTheClaimIsStillTheWindowAsync() {
    var provider = new ScriptedProvider(_sample) { Database = "orders_db" };
    var options = new TableStatisticsOptions { SampleJitter = 0.5 };
    await using var host = new SamplerHost(provider, options, draw: 0.5);

    var next = host.NextSample();
    await host.StartAsync();
    var due = await host.Clock.NextArmedAsync(_wait);
    host.Clock.Advance(due);
    await next.WaitAsync(_wait);

    var windows = SampleWindows.For(options.PendingReclamationSampleInterval, "orders_db", 0.5);
    var (window, wait) = windows.Next(_start, 0.5);
    await Assert.That(due).IsEqualTo(wait);
    await Assert.That(wait - (TimeSpan.FromTicks(window - _start.UtcTicks) + (options.PendingReclamationSampleInterval * 0.25)))
      .IsGreaterThanOrEqualTo(TimeSpan.Zero).And.IsLessThan(TimeSpan.FromMilliseconds(1))
      .Because("a quarter of the interval into the window, rounded up to the millisecond a timer is armed in");
    await Assert.That(provider.Requests[0].ClaimKey).IsEqualTo("whizbang:pending-reclamation:" + window.ToString(CultureInfo.InvariantCulture));
  }

  [Test]
  public async Task ADatabaseNameThatCannotBeRead_IsLogged_AndTheReadingStillRunsAsync() {
    var provider = new ScriptedProvider(_sample) { DatabaseFailure = new InvalidOperationException("no catalog") };
    var options = new TableStatisticsOptions();
    await using var host = new SamplerHost(provider, options);

    var took = await host.StartAndWaitForSampleAsync();

    await Assert.That(took).IsTrue();
    await Assert.That(provider.Requests[0].ClaimKey)
      .IsEqualTo("whizbang:pending-reclamation:" + _windowAfter(_start, options, "").ToString(CultureInfo.InvariantCulture));
  }

  [Test]
  public async Task AProviderDisposedWhileTheDatabaseIsNamed_StopsTheSamplerAsync() {
    var provider = new ScriptedProvider(_sample) { DatabaseFailure = new ObjectDisposedException("data source") };
    await using var host = new SamplerHost(provider, new TableStatisticsOptions());

    await host.StartAsync();
    await host.Sampler.ExecuteTask!.WaitAsync(_wait);

    await Assert.That(provider.Requests).IsEmpty();
  }

  [Test]
  public async Task AnInstanceThatDoesNotTakeTheNextWindow_ClearsItsReadingAsync() {
    // An instance that reported the last window and then lost the claim must not keep reporting it: two
    // instances would then report the same store, and a dashboard summing them would double it.
    var provider = new ScriptedProvider(_sample, null);
    var options = new TableStatisticsOptions();
    await using var host = new SamplerHost(provider, options);

    await host.StartAndWaitForSampleAsync();
    var before = host.Read();
    var due = await host.Clock.NextArmedAsync(_wait);
    var next = host.NextSample();
    host.Clock.Advance(due);
    var took = await next.WaitAsync(_wait);

    await Assert.That(before).IsNotEmpty();
    await Assert.That(took).IsFalse();
    await Assert.That(host.Read()).IsEmpty();
    var first = _windowAfter(_start, options, "");
    await Assert.That(provider.Requests[1].ClaimKey)
      .IsEqualTo("whizbang:pending-reclamation:" + (first + options.PendingReclamationSampleInterval.Ticks).ToString(CultureInfo.InvariantCulture))
      .Because("the sampler waits for the start of the next window, the moment every instance asks for it");
  }

  [Test]
  public async Task AFailedSample_IsLogged_AndTheNextWindowIsStillSampledAsync() {
    var provider = new ScriptedProvider(new InvalidOperationException("the store refused"), _sample);
    await using var host = new SamplerHost(provider, new TableStatisticsOptions());

    var first = host.NextSample();
    await host.StartAsync();
    host.Clock.Advance(await host.Clock.NextArmedAsync(_wait));
    var due = await host.Clock.NextArmedAsync(_wait);
    var next = host.NextSample();
    host.Clock.Advance(due);
    var took = await next.WaitAsync(_wait);

    await Assert.That(first.IsCompleted).IsFalse().Because("a failed read reports no sample");
    await Assert.That(took).IsTrue()
      .Because("one failed read costs one window, never the sampler");
    await Assert.That(provider.Requests.Count).IsEqualTo(2);
  }

  [Test]
  public async Task WithNoOneListening_TheSampleIsStillReported_AndNothingFailsAsync() {
    // SampleCompleted is optional: a host that never subscribes still gets the gauges, and the raise is not a failure.
    var provider = new ScriptedProvider(_sample);
    await using var host = new SamplerHost(provider, new TableStatisticsOptions(), subscribe: false);

    await host.StartAsync();
    host.Clock.Advance(await host.Clock.NextArmedAsync(_wait));
    // The timer for the next window is armed only once this window's sample is reported and raised.
    await host.Clock.NextArmedAsync(_wait);

    await Assert.That(provider.Requests.Count).IsEqualTo(1);
    await Assert.That(host.Read()).Contains(("whizbang.maintenance.pending_rows", 10_000d, DEDUP));
    await Assert.That(host.Logger.Collector.GetSnapshot().Where(r => r.Level >= LogLevel.Warning)).IsEmpty()
      .Because("raising the event with no handler must not fail the sample");
  }

  [Test]
  public async Task AZeroInterval_NeverAsksTheProviderAsync() {
    var provider = new ScriptedProvider(_sample);
    await using var host = new SamplerHost(provider, new TableStatisticsOptions { PendingReclamationSampleInterval = TimeSpan.Zero });

    await host.StartAsync();
    await host.Sampler.ExecuteTask!.WaitAsync(_wait);

    await Assert.That(provider.Requests).IsEmpty()
      .Because("zero is the documented way to turn the reading off");
  }

  [Test]
  public async Task WithNoProvider_TheSamplerStopsAsync() {
    await using var host = new SamplerHost(provider: null, new TableStatisticsOptions());

    await host.StartAsync();
    await host.Sampler.ExecuteTask!.WaitAsync(_wait);

    await Assert.That(host.Sampler.ExecuteTask.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task AProviderDisposedUnderIt_StopsTheSamplerAsync() {
    // The host disposes its services while shutting down, and a read that lands then is not a failure to log.
    var provider = new ScriptedProvider(new ObjectDisposedException("data source"));
    await using var host = new SamplerHost(provider, new TableStatisticsOptions());

    await host.StartAsync();
    host.Clock.Advance(await host.Clock.NextArmedAsync(_wait));
    await host.Sampler.ExecuteTask!.WaitAsync(_wait);

    await Assert.That(provider.Requests.Count).IsEqualTo(1);
  }

  [Test]
  public async Task WithoutALoggerOrAClock_TheSamplerStillRunsAsync() {
    var provider = new ScriptedProvider(_sample);
    var services = new ServiceCollection();
    services.AddSingleton<ITableStatisticsProvider>(provider);
    await using var container = services.BuildServiceProvider();
    using var factory = new TestMeterFactory();
    // The system clock and random source: a one-tick interval so the first window starts at once.
    var sampler = new PendingReclamationSampler(
      container.GetRequiredService<IServiceScopeFactory>(),
      new MaintenanceMetrics(new WhizbangMetrics(factory)),
      Options.Create(new TableStatisticsOptions { PendingReclamationSampleInterval = TimeSpan.FromTicks(1) }),
      logger: null);
    var sampled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    sampler.SampleCompleted += took => sampled.TrySetResult(took);

    using var cts = new CancellationTokenSource();
    await sampler.StartAsync(cts.Token);
    var took = await sampled.Task.WaitAsync(_wait);
    await cts.CancelAsync();
    await sampler.StopAsync(CancellationToken.None);

    await Assert.That(took).IsTrue();
  }

  [Test]
  public async Task WithoutOptions_TheSamplerRefusesToBeBuiltAsync() {
    await using var container = new ServiceCollection().BuildServiceProvider();
    using var factory = new TestMeterFactory();

    await Assert.That(() => new PendingReclamationSampler(
        container.GetRequiredService<IServiceScopeFactory>(),
        new MaintenanceMetrics(new WhizbangMetrics(factory)),
        options: null!,
        logger: null))
      .Throws<ArgumentNullException>()
      .Because("the interval and the cap come from the options; there is no safe default for a missing one");
  }

  /// <summary>The window the first reading after <paramref name="now"/> claims, with no jitter drawn.</summary>
  private static long _windowAfter(DateTimeOffset now, TableStatisticsOptions options, string database) =>
    SampleWindows.For(options.PendingReclamationSampleInterval, database, options.SampleJitter).Next(now, 0).Window;

  /// <summary>A random source that always draws the same share.</summary>
  private sealed class FixedDraw(double draw) : Random {
    public override double NextDouble() => draw;
  }

  /// <summary>A sampler on a fake clock, with a listener on its own meter.</summary>
  private sealed class SamplerHost : IAsyncDisposable {
    private readonly ServiceProvider _container;
    private readonly TestMeterFactory _factory = new();
    private readonly MeterListener _listener = new();
    private readonly List<(string Name, double Value, string? Subject)> _readings = [];
    private readonly CancellationTokenSource _stopping = new();
    private TaskCompletionSource<bool> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SamplerHost(ScriptedProvider? provider, TableStatisticsOptions options, double draw = 0, bool subscribe = true) {
      var services = new ServiceCollection();
      if (provider is not null) {
        services.AddSingleton<ITableStatisticsProvider>(provider);
      }
      _container = services.BuildServiceProvider();
      var metrics = new MaintenanceMetrics(new WhizbangMetrics(_factory));
      Sampler = new PendingReclamationSampler(
        _container.GetRequiredService<IServiceScopeFactory>(),
        metrics,
        Options.Create(options),
        Logger,
        Clock,
        new FixedDraw(draw));
      if (subscribe) {
        Sampler.SampleCompleted += took => Volatile.Read(ref _next).TrySetResult(took);
      }

      var meter = _factory.CreatedMeters[0];
      _listener.InstrumentPublished = (instrument, listener) => {
        if (instrument.Meter == meter && (instrument.Name == "whizbang.maintenance.pending_rows"
            || instrument.Name == "whizbang.ephemeral.history_walk_remaining")) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _record(instrument, value, tags));
      _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => _record(instrument, value, tags));
      _listener.Start();
    }

    public ArmedTimerClock Clock { get; } = new(_start);

    /// <summary>What the sampler logs.</summary>
    public FakeLogger<PendingReclamationSampler> Logger { get; } = new();

    public PendingReclamationSampler Sampler { get; }

    /// <summary>The next sample's completion, with whether this instance took the window.</summary>
    public Task<bool> NextSample() {
      var next = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Volatile.Write(ref _next, next);
      return next.Task;
    }

    public Task StartAsync() => Sampler.StartAsync(_stopping.Token);

    /// <summary>Starts the sampler, lets the clock reach its first window, and returns that sample's outcome.</summary>
    public async Task<bool> StartAndWaitForSampleAsync() {
      var next = NextSample();
      await StartAsync();
      Clock.Advance(await Clock.NextArmedAsync(_wait));
      return await next.WaitAsync(_wait);
    }

    public async Task StopAsync() {
      await _stopping.CancelAsync();
      await Sampler.StopAsync(CancellationToken.None);
    }

    public List<(string Name, double Value, string? Subject)> Read() {
      _readings.Clear();
      _listener.RecordObservableInstruments();
      return [.. _readings];
    }

    private void _record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
      string? subject = null;
      foreach (var tag in tags) {
        if (tag.Key is "task" or "event_type") {
          subject = tag.Value?.ToString();
        }
      }
      _readings.Add((instrument.Name, value, subject));
    }

    public async ValueTask DisposeAsync() {
      await StopAsync();
      _listener.Dispose();
      _factory.Dispose();
      _stopping.Dispose();
      await _container.DisposeAsync();
    }
  }

  /// <summary>Answers each sample with the next scripted outcome: a sample, null (not this instance's window) or a failure.</summary>
  private sealed class ScriptedProvider(params object?[] outcomes) : ITableStatisticsProvider {
    private int _calls;

    /// <summary>The database the provider names; its windows' phase is read from it.</summary>
    public string? Database { get; init; }

    /// <summary>Thrown instead of naming the database, when set.</summary>
    public Exception? DatabaseFailure { get; init; }

    public Task<string?> GetDatabaseNameAsync(CancellationToken ct = default) =>
      DatabaseFailure is null ? Task.FromResult(Database) : Task.FromException<string?>(DatabaseFailure);

    public List<PendingReclamationRequest> Requests { get; } = [];

    public Task<PendingReclamation?> SamplePendingReclamationAsync(
        PendingReclamationRequest request, CancellationToken ct = default) {
      lock (Requests) {
        Requests.Add(request);
      }
      var outcome = outcomes[Math.Min(Interlocked.Increment(ref _calls) - 1, outcomes.Length - 1)];
      return outcome is Exception failure
        ? Task.FromException<PendingReclamation?>(failure)
        : Task.FromResult((PendingReclamation?)outcome);
    }

    public Task<IReadOnlyDictionary<string, long>> GetEstimatedTableSizesAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());

    public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct = default) =>
      Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long>());
  }

  /// <summary>A fake clock that reports each timer the sampler arms, with its due time.</summary>
  private sealed class ArmedTimerClock(DateTimeOffset start) : FakeTimeProvider(start) {
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    /// <summary>The due time of the next timer armed.</summary>
    public async Task<TimeSpan> NextArmedAsync(TimeSpan timeout) {
      using var cts = new CancellationTokenSource(timeout);
      return await _armed.Reader.ReadAsync(cts.Token);
    }
  }
}
