// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The received-stream re-sequence runs on a schedule by default (#1627): the normal flow lets a late event in and
/// rewinds the read model, and the scheduled repair then stores each origin's events in that origin's order, so a read
/// by version agrees with the replay. It walks the store a bounded number of streams per maintenance cycle, resumes
/// where it stopped, and pauses for the configured interval once a lap has walked the whole store.
/// </summary>
[Category("Core")]
[Category("Workers")]
public partial class ReceivedStreamResequenceStepTests {
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

  private sealed class RecordingResequencer(params Guid?[] resumes) : IReceivedStreamResequencer {
    private int _calls;
    public List<ReceivedStreamResequenceRequest> Requests { get; } = [];

    public Task<ReceivedStreamResequenceReport> ResequenceAsync(
        ReceivedStreamResequenceRequest request, CancellationToken cancellationToken = default) {
      request.Validate();
      Requests.Add(request);
      var resume = _calls < resumes.Length ? resumes[_calls] : null;
      _calls++;
      var moved = new StreamResequence(Guid.Parse("00000000-0000-0000-0000-0000000000a1"),
        [new ResequencedEvent(Guid.Parse("00000000-0000-0000-0000-0000000000e1"), 2, 1)], 1, 0);
      var skipped = new StreamLeftAlone(Guid.Parse("00000000-0000-0000-0000-0000000000a2"), ResequenceSkipReason.Busy);
      return Task.FromResult(new ReceivedStreamResequenceReport(request.RunId, request.DryRun, 2, [moved], [skipped], resume));
    }
  }

  private sealed class EmptyResequencer : IReceivedStreamResequencer {
    public int Calls { get; private set; }
    public Task<ReceivedStreamResequenceReport> ResequenceAsync(
        ReceivedStreamResequenceRequest request, CancellationToken cancellationToken = default) {
      Calls++;
      return Task.FromResult(new ReceivedStreamResequenceReport(request.RunId, request.DryRun, 0, [], [], null));
    }
  }

  private sealed class CapturingLogger : ILogger<ReceivedStreamResequenceStep> {
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_entries) { _entries.Add((logLevel, formatter(state, exception))); }
    }
    public List<(LogLevel Level, string Message)> Entries { get { lock (_entries) { return [.. _entries]; } } }
  }

  private static ServiceProvider _services(IReceivedStreamResequencer? resequencer, TimeProvider clock,
      ReceivedStreamResequenceOptions? options = null) {
    var services = new ServiceCollection();
    if (resequencer is not null) {
      services.AddSingleton(resequencer);
    }
    services.AddSingleton(clock);
    if (options is not null) {
      services.AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(options));
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task TheDefaults_RunTheRepair_HourlyInBoundedCyclesAsync() {
    var options = new ReceivedStreamResequenceOptions();

    await Assert.That(options.Enabled).IsTrue()
      .Because("the decision (#1627) runs the repair on a schedule by default, not by hand");
    await Assert.That(options.Interval).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(options.BatchSize).IsEqualTo(ReceivedStreamResequenceRequest.DEFAULT_BATCH_SIZE);
    await Assert.That(options.MaxStreamsPerCycle).IsEqualTo(1000);
  }

  [Test]
  public async Task AFirstCycle_WalksABoundedNumberOfStreams_FromTheStart_AndSaysWhoAndWhyAsync() {
    var resequencer = new RecordingResequencer();
    var clock = new FakeTimeProvider(_t0);
    await using var services = _services(resequencer, clock, new ReceivedStreamResequenceOptions { BatchSize = 25, MaxStreamsPerCycle = 300 });
    var step = new ReceivedStreamResequenceStep(NullLogger.Instance);

    var report = await step.ResequenceAsync(services, CancellationToken.None);

    await Assert.That(report).IsNotNull();
    var request = resequencer.Requests.Single();
    await Assert.That(request.DryRun).IsFalse();
    await Assert.That(request.BatchSize).IsEqualTo(25);
    await Assert.That(request.MaxStreams).IsEqualTo(300);
    await Assert.That(request.StartAfterStreamId).IsNull();
    await Assert.That(request.RequestedBy).IsEqualTo(ReceivedStreamResequenceStep.REQUESTED_BY);
    await Assert.That(request.Reason).Contains("#1627");
    await Assert.That(step.Name).IsEqualTo("received-stream-resequence");
  }

  [Test]
  public async Task ACycleThatStopsPartWay_IsResumedByTheNextCycle_AndOnlyAWholeLapWaitsTheIntervalAsync() {
    var resume = Guid.Parse("00000000-0000-0000-0000-00000000beef");
    var resequencer = new RecordingResequencer(resume, null);
    var clock = new FakeTimeProvider(_t0);
    await using var services = _services(resequencer, clock, new ReceivedStreamResequenceOptions { Interval = TimeSpan.FromMinutes(30) });
    var step = new ReceivedStreamResequenceStep(NullLogger.Instance);

    _ = await step.ResequenceAsync(services, CancellationToken.None);
    _ = await step.ResequenceAsync(services, CancellationToken.None);
    var paused = await step.ResequenceAsync(services, CancellationToken.None);

    await Assert.That(resequencer.Requests.Count).IsEqualTo(2)
      .Because("a lap that stopped at its bound continues on the next cycle; once it walked the whole store it waits");
    await Assert.That(resequencer.Requests[1].StartAfterStreamId).IsEqualTo(resume);
    await Assert.That(paused).IsNull();

    clock.Advance(TimeSpan.FromMinutes(29));
    _ = await step.ResequenceAsync(services, CancellationToken.None);
    await Assert.That(resequencer.Requests.Count).IsEqualTo(2).Because("the interval has not passed");

    clock.Advance(TimeSpan.FromMinutes(1));
    _ = await step.ResequenceAsync(services, CancellationToken.None);
    await Assert.That(resequencer.Requests.Count).IsEqualTo(3);
    await Assert.That(resequencer.Requests[2].StartAfterStreamId).IsNull()
      .Because("a new lap starts from the first stream again");
  }

  [Test]
  public async Task ARunThatChangedSomething_IsLoggedAsInformation_AndAQuietOneAsDebugAsync() {
    var logger = new CapturingLogger();
    var clock = new FakeTimeProvider(_t0);
    await using var busy = _services(new RecordingResequencer(), clock);
    _ = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(busy, CancellationToken.None);
    await using var quiet = _services(new EmptyResequencer(), clock);
    _ = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(quiet, CancellationToken.None);

    var entries = logger.Entries;
    await Assert.That(entries.Count(e => e.Level == LogLevel.Information && e.Message.Contains("Re-sequenced 1 stream(s)"))).IsEqualTo(1);
    await Assert.That(entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("Re-sequenced 0 stream(s)"))).IsEqualTo(1);
  }

  // #2994: answers each request with what the test scripted for it.
  private sealed class ScriptedResequencer(Func<ReceivedStreamResequenceRequest, ReceivedStreamResequenceReport> answer)
      : IReceivedStreamResequencer {
    public List<ReceivedStreamResequenceRequest> Requests { get; } = [];

    public Task<ReceivedStreamResequenceReport> ResequenceAsync(
        ReceivedStreamResequenceRequest request, CancellationToken cancellationToken = default) {
      Requests.Add(request);
      return Task.FromResult(answer(request));
    }
  }

  private static StreamResequence _resequenced(int rewinds) => new(
    Guid.Parse("00000000-0000-0000-0000-0000000000a1"),
    [new ResequencedEvent(Guid.Parse("00000000-0000-0000-0000-0000000000e1"), 2, 1)], rewinds, 0);

  [Test]
  public async Task TheDefaults_DeclareTheRewinds_CappedPerPassAsync() {
    var options = new ReceivedStreamResequenceOptions();

    await Assert.That(options.Mode).IsEqualTo(ReceivedStreamResequenceMode.Declare)
      .Because("the first deploy repairs every environment with no configuration (#2994)");
    await Assert.That(options.MaxRewindsPerPass).IsEqualTo(100);
  }

  [Test]
  public async Task ADeclareMode_PassesTheCapOnRewinds_AndResumesWhereItStoppedAsync() {
    var resume = Guid.Parse("00000000-0000-0000-0000-00000000beef");
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5, [_resequenced(rewinds: 3)], [], request.StartAfterStreamId is null ? resume : null) {
      RewindCapReached = request.StartAfterStreamId is null,
    });
    var logger = new CapturingLogger();
    var clock = new FakeTimeProvider(_t0);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var (outOfOrder, declared) = (new List<(long Value, string? Mode)>(), new List<long>());
    using var listener = _listen(meters, outOfOrder, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(clock)
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions { MaxRewindsPerPass = 3 }))
      .BuildServiceProvider();
    var step = new ReceivedStreamResequenceStep(logger);

    var capped = await step.ResequenceAsync(services, CancellationToken.None);
    var resumed = await step.ResequenceAsync(services, CancellationToken.None);

    await Assert.That(resequencer.Requests[0].DryRun).IsFalse();
    await Assert.That(resequencer.Requests[0].MaxRewinds).IsEqualTo(3);
    await Assert.That(capped!.RewindCapReached).IsTrue();
    await Assert.That(resequencer.Requests[1].StartAfterStreamId).IsEqualTo(resume)
      .Because("a pass that stopped at its cap continues there on the next cycle, without waiting the interval");
    await Assert.That(resumed!.RewindCapReached).IsFalse();
    var passes = logger.Entries.Where(e => e.Level == LogLevel.Information
      && e.Message.StartsWith("Received stream re-sequence (Declare): 1 stream(s) out of their origins' order, 3 perspective rewind(s)", StringComparison.Ordinal)).ToList();
    await Assert.That(passes.Count).IsEqualTo(2);
    await Assert.That(passes[0].Message).Contains("stopped at the cap of 3 rewind(s) a pass");
    await Assert.That(passes[1].Message).Contains("under the cap");
    listener.RecordObservableInstruments();
    await Assert.That(outOfOrder.Where(o => o.Mode is not null).Select(o => $"{o.Value} {o.Mode}").ToList()).IsEquivalentTo(["2 declare"])
      .Because("one stream out of order in each of the two passes, counted under the mode that stored them");
    await Assert.That(declared.Sum()).IsEqualTo(6L).Because("three rewinds declared in each pass");
  }

  [Test]
  public async Task ADryRunMode_AsksForADryRun_AndCountsWhatItWouldDeclareAsync() {
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5, [_resequenced(rewinds: 2)], [], null));
    var logger = new CapturingLogger();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var (outOfOrder, declared) = (new List<(long Value, string? Mode)>(), new List<long>());
    using var listener = _listen(meters, outOfOrder, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0))
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions {
        Mode = ReceivedStreamResequenceMode.DryRun,
        MaxRewindsPerPass = 1,
      }))
      .BuildServiceProvider();

    var report = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(services, CancellationToken.None);

    await Assert.That(resequencer.Requests.Single().DryRun).IsTrue();
    await Assert.That(resequencer.Requests.Single().MaxRewinds).IsNull().Because("a dry run declares nothing, so no cap bounds it");
    await Assert.That(report!.Rewinds).IsEqualTo(2);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message.StartsWith("Received stream re-sequence (DryRun): 1 stream(s) out of their origins' order, 2 perspective rewind(s), under the cap", StringComparison.Ordinal)))
      .IsEqualTo(1);
    listener.RecordObservableInstruments();
    await Assert.That(outOfOrder.Where(o => o.Mode is not null).Select(o => $"{o.Value} {o.Mode}").ToList()).IsEquivalentTo(["1 dry_run"]);
    await Assert.That(declared.Sum()).IsEqualTo(0L).Because("a dry run declares no rewind");
  }

  [Test]
  public async Task APassThatDeclaresNothingAtItsCap_SaysSo_AndCountsNothingAsync() {
    // A cap of zero: the walk waits where it is.
    var resequencer = new ScriptedResequencer(request => new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, 5, [], [], Guid.Empty) { RewindCapReached = true });
    var logger = new CapturingLogger();
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var (outOfOrder, declared) = (new List<(long Value, string? Mode)>(), new List<long>());
    using var listener = _listen(meters, outOfOrder, declared);
    var services = new ServiceCollection()
      .AddSingleton<IReceivedStreamResequencer>(resequencer)
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_t0))
      .AddSingleton(new Whizbang.Core.Observability.PerspectiveMetrics(
        new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>())))
      .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Options.Create(new ReceivedStreamResequenceOptions { MaxRewindsPerPass = 0 }))
      .BuildServiceProvider();

    _ = await new ReceivedStreamResequenceStep(logger).ResequenceAsync(services, CancellationToken.None);

    await Assert.That(logger.Entries.Count(e => e.Message.Contains("0 stream(s) out of their origins' order, 0 perspective rewind(s); stopped at the cap of 0 rewind(s) a pass", StringComparison.Ordinal)))
      .IsEqualTo(1);
    listener.RecordObservableInstruments();
    await Assert.That(outOfOrder.Sum(o => o.Value)).IsEqualTo(0L);
    await Assert.That(declared.Sum()).IsEqualTo(0L);
  }

  private static System.Diagnostics.Metrics.MeterListener _listen(
      ServiceProvider meters, List<(long Value, string? Mode)> outOfOrder, List<long> declared) {
    var factory = meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name.StartsWith("whizbang.perspective.received_stream_resequence.", StringComparison.Ordinal)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
      if (instrument.Name.EndsWith(".out_of_order", StringComparison.Ordinal)) {
        string? mode = null;
        foreach (var tag in tags) {
          mode = tag.Key == "mode" ? tag.Value as string : mode;
        }
        outOfOrder.Add((value, mode));
      } else if (instrument.Name.EndsWith(".declared", StringComparison.Ordinal)) {
        declared.Add(value);
      }
    });
    listener.Start();
    return listener;
  }

  [Test]
  public async Task Disabled_OrWithoutARepairRegistered_DoesNothingAsync() {
    var clock = new FakeTimeProvider(_t0);
    var resequencer = new EmptyResequencer();
    await using var off = _services(resequencer, clock, new ReceivedStreamResequenceOptions { Enabled = false });
    await using var none = _services(null, clock);
    var step = ReceivedStreamResequenceStep.FromServices(none);

    await Assert.That(await step.ResequenceAsync(off, CancellationToken.None)).IsNull();
    await Assert.That(await step.ResequenceAsync(none, CancellationToken.None)).IsNull();
    await Assert.That(resequencer.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task RunAsync_RunsOneCycle_OnTheSystemClockWhenTheHostRegistersNoneAsync() {
    var resequencer = new EmptyResequencer();
    var services = new ServiceCollection().AddSingleton<IReceivedStreamResequencer>(resequencer).BuildServiceProvider();
    await using (services) {
      await new ReceivedStreamResequenceStep(NullLogger.Instance).RunAsync(services, CancellationToken.None);
    }

    await Assert.That(resequencer.Calls).IsEqualTo(1);
  }

  [Test]
  public async Task TheArguments_AreCheckedAsync() {
    await Assert.That(() => ReceivedStreamResequenceStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new ReceivedStreamResequenceStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new ReceivedStreamResequenceStep(NullLogger.Instance).ResequenceAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheValidator_RefusesBoundsThatWouldWalkNothingOrSpinAsync() {
    var validator = new ReceivedStreamResequenceOptionsValidator();

    var valid = validator.Validate(null, new ReceivedStreamResequenceOptions());
    var invalid = validator.Validate(null, new ReceivedStreamResequenceOptions {
      Interval = TimeSpan.Zero,
      BatchSize = 0,
      MaxStreamsPerCycle = 0,
    });

    await Assert.That(valid.Succeeded).IsTrue();
    await Assert.That(invalid.Failed).IsTrue();
    await Assert.That(invalid.Failures!.Count()).IsEqualTo(3);
    await Assert.That(invalid.FailureMessage).Contains("Whizbang:ReceivedStreamResequence:Interval");
    await Assert.That(() => validator.Validate(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheTurnkeyPipeline_BindsTheOptionsFromConfiguration_AndValidatesThemAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:ReceivedStreamResequence:Enabled"] = "false",
      ["Whizbang:ReceivedStreamResequence:Interval"] = "00:10:00",
      ["Whizbang:ReceivedStreamResequence:BatchSize"] = "7",
      ["Whizbang:ReceivedStreamResequence:MaxStreamsPerCycle"] = "70",
      ["Whizbang:ReceivedStreamResequence:Mode"] = "DryRun",
      ["Whizbang:ReceivedStreamResequence:MaxRewindsPerPass"] = "12",
    }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    ReceivedStreamResequenceOptions.AddTo(services);
    await using var provider = services.BuildServiceProvider();

    var bound = provider.GetRequiredService<IOptions<ReceivedStreamResequenceOptions>>().Value;

    await Assert.That(bound.Enabled).IsFalse();
    await Assert.That(bound.Interval).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(bound.BatchSize).IsEqualTo(7);
    await Assert.That(bound.MaxStreamsPerCycle).IsEqualTo(70);
    await Assert.That(bound.Mode).IsEqualTo(ReceivedStreamResequenceMode.DryRun);
    await Assert.That(bound.MaxRewindsPerPass).IsEqualTo(12);
    await Assert.That(provider.GetServices<IValidateOptions<ReceivedStreamResequenceOptions>>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task WithoutConfiguration_TheDefaultsStandAsync() {
    var services = new ServiceCollection();
    ReceivedStreamResequenceOptions.AddTo(services);
    ReceivedStreamResequenceOptions.AddTo(services);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<ReceivedStreamResequenceOptions>>().Value.Enabled).IsTrue();
    await Assert.That(provider.GetServices<IValidateOptions<ReceivedStreamResequenceOptions>>().Count()).IsEqualTo(1)
      .Because("registering twice must not validate twice");
    await Assert.That(() => ReceivedStreamResequenceOptions.AddTo(null!)).Throws<ArgumentNullException>();
  }
}
