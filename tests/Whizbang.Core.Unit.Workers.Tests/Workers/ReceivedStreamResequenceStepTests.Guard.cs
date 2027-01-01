// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The convergence guard of the scheduled re-sequence (#3133): a stream re-sequenced again with no new received events
/// since its previous re-sequence is counted and named in a warning the first time it repeats, and one that keeps coming
/// back past <see cref="ReceivedStreamResequenceOptions.MaxRepeatsWithoutNewEvents"/> is held, counted and named once,
/// instead of being rewound again. What the repair records and decides is tested against a database in
/// <c>ReceivedStreamResequenceSqlTests.Guard</c>; these tests hold the step to reporting it.
/// </summary>
public partial class ReceivedStreamResequenceStepTests {
  private static readonly Guid _repeating = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

  private static StreamResequence _again(int repeats) => new(
    _repeating, [new ResequencedEvent(Guid.Parse("00000000-0000-0000-0000-0000000000e2"), 3, 2)], 1, 0) { Repeats = repeats };

  private static StreamLeftAlone _held(bool newly) => new(_repeating, ResequenceSkipReason.Held) { NewlyHeld = newly };

  /// <summary>The step's services with a script of reports, one a pass, and the guard's counters listened to.</summary>
  private sealed class GuardHarness : IAsyncDisposable {
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly System.Diagnostics.Metrics.MeterListener _listener;
    private readonly List<(string Name, long Value, string? Mode)> _measurements = [];

    public GuardHarness(ReceivedStreamResequenceOptions options, params Func<ReceivedStreamResequenceRequest, ReceivedStreamResequenceReport>[] passes) {
      var factory = _meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
      _listener = new System.Diagnostics.Metrics.MeterListener {
        InstrumentPublished = (instrument, l) => {
          if (instrument.Meter.Scope == factory && instrument.Name.StartsWith("whizbang.perspective.received_stream_resequence.", StringComparison.Ordinal)) {
            l.EnableMeasurementEvents(instrument);
          }
        },
      };
      _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
        string? mode = null;
        foreach (var tag in tags) {
          mode = tag.Key == "mode" ? tag.Value as string : mode;
        }
        _measurements.Add((instrument.Name, value, mode));
      });
      _listener.Start();
      var pass = 0;
      Resequencer = new ScriptedResequencer(request => passes[pass++](request));
      Clock = new FakeTimeProvider(_t0);
      Options = options;
      Services = new ServiceCollection()
        .AddSingleton<IReceivedStreamResequencer>(Resequencer)
        .AddSingleton<TimeProvider>(Clock)
        .AddSingleton(new PerspectiveMetrics(new WhizbangMetrics(meterFactory: factory)))
        .AddSingleton<IOptions<ReceivedStreamResequenceOptions>>(Microsoft.Extensions.Options.Options.Create(options))
        .BuildServiceProvider();
      Step = new ReceivedStreamResequenceStep(Logger);
    }

    public ScriptedResequencer Resequencer { get; }
    public FakeTimeProvider Clock { get; }
    public ReceivedStreamResequenceOptions Options { get; }
    public ServiceProvider Services { get; }
    public CapturingLogger Logger { get; } = new();
    public ReceivedStreamResequenceStep Step { get; }

    /// <summary>Runs one pass, then moves the clock past the interval, so the next call starts a new lap.</summary>
    public async Task<ReceivedStreamResequenceReport?> PassAsync() {
      var report = await Step.ResequenceAsync(Services, CancellationToken.None);
      Clock.Advance(Options.Interval);
      return report;
    }

    /// <summary>
    /// The running totals of one of the re-sequence's counters by mode, each as "total mode" (a passive counter reports
    /// its totals when observed; a counter never added to reports none by mode).
    /// </summary>
    public List<string> Counted(string suffix) {
      _measurements.Clear();
      _listener.RecordObservableInstruments();
      return [.. _measurements.Where(m => m.Mode is not null && m.Name.EndsWith(suffix, StringComparison.Ordinal)).Select(m => $"{m.Value} {m.Mode}")];
    }

    public List<string> Warnings => [.. Logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)];

    public async ValueTask DisposeAsync() {
      _listener.Dispose();
      await Services.DisposeAsync();
      await _meters.DisposeAsync();
    }
  }

  private static Func<ReceivedStreamResequenceRequest, ReceivedStreamResequenceReport> _answer(
      IReadOnlyList<StreamResequence> resequenced, params StreamLeftAlone[] skipped) =>
    request => new ReceivedStreamResequenceReport(request.RunId, request.DryRun, 1, resequenced, skipped, null);

  [Test]
  public async Task TheDefaults_HoldAStreamThatComesBackAfterOneRepeatWithoutNewReceivedEventsAsync() {
    var options = new ReceivedStreamResequenceOptions();

    await Assert.That(options.MaxRepeatsWithoutNewEvents).IsEqualTo(1)
      .Because("one repeat is allowed (a change of the order rule can move a settled stream once more); a second is held (#3133)");
  }

  [Test]
  public async Task EachMode_AsksTheRepairToHoldAStreamPastTheBoundOnRepeatsAsync() {
    await using var declare = new GuardHarness(new ReceivedStreamResequenceOptions { MaxRepeatsWithoutNewEvents = 3 }, _answer([]));
    await using var dryRun = new GuardHarness(new ReceivedStreamResequenceOptions {
      MaxRepeatsWithoutNewEvents = 0,
      Mode = ReceivedStreamResequenceMode.DryRun,
    }, _answer([]));

    _ = await declare.PassAsync();
    _ = await dryRun.PassAsync();

    await Assert.That(declare.Resequencer.Requests.Single().MaxRepeatsWithoutNewEvents).IsEqualTo(3);
    await Assert.That(dryRun.Resequencer.Requests.Single().MaxRepeatsWithoutNewEvents).IsEqualTo(0)
      .Because("a dry run reports the holds a declaring pass would make");
  }

  [Test]
  public async Task AStreamReSequencedAgainWithNoNewReceivedEvents_IsCountedEachTime_AndWarnedOnceAsync() {
    await using var harness = new GuardHarness(new ReceivedStreamResequenceOptions { MaxRepeatsWithoutNewEvents = 5 },
      _answer([_again(repeats: 0)]), _answer([_again(repeats: 1)]), _answer([_again(repeats: 2)]));

    _ = await harness.PassAsync();
    _ = await harness.PassAsync();
    _ = await harness.PassAsync();

    await Assert.That(harness.Counted(".repeats")).IsEquivalentTo(["2 declare"])
      .Because("the second and third re-sequences each came with no new received events since the one before");
    var warnings = harness.Warnings;
    await Assert.That(warnings.Count).IsEqualTo(1).Because("the warning names the stream the first time it repeats, not every time");
    await Assert.That(warnings[0]).Contains(_repeating.ToString());
    await Assert.That(warnings[0]).Contains("again with no new received events");
    await Assert.That(warnings[0]).Contains("Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents");
    await Assert.That(warnings[0]).Contains("(5)");
    await Assert.That(harness.Logger.Entries.Count(e => e.Level == LogLevel.Information
      && e.Message.Contains($"{_repeating}: 1 moved", StringComparison.Ordinal)
      && e.Message.Contains("repeat 2 with no new received events", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the run's summary says which streams came back, and how many times in a row");
  }

  [Test]
  public async Task AHeldStream_IsCountedEveryPass_AndWarnedOnceWhenItIsFirstHeldAsync() {
    await using var harness = new GuardHarness(new ReceivedStreamResequenceOptions(),
      _answer([], _held(newly: true)), _answer([], _held(newly: false)));

    var first = await harness.PassAsync();
    _ = await harness.PassAsync();

    await Assert.That(first!.Skipped.Single().Reason).IsEqualTo(ResequenceSkipReason.Held);
    await Assert.That(harness.Counted(".held")).IsEquivalentTo(["2 declare"])
      .Because("a held stream the window still marks is reported on every pass");
    await Assert.That(harness.Counted(".repeats")).IsEmpty().Because("a held stream was not re-sequenced again");
    var warnings = harness.Warnings;
    await Assert.That(warnings.Count).IsEqualTo(1).Because("the stream is named once, when it is first held");
    await Assert.That(warnings[0]).Contains(_repeating.ToString());
    await Assert.That(warnings[0]).Contains("held");
    await Assert.That(warnings[0]).Contains("not rewound again");
    await Assert.That(warnings[0]).Contains("Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents (1)");
  }

  [Test]
  public async Task ADryRun_CountsTheRepeatsAndHoldsItWouldMake_AndWarnsOfNoneAsync() {
    await using var harness = new GuardHarness(new ReceivedStreamResequenceOptions { Mode = ReceivedStreamResequenceMode.DryRun },
      _answer([_again(repeats: 1)], _held(newly: true)));

    _ = await harness.PassAsync();

    await Assert.That(harness.Counted(".repeats")).IsEquivalentTo(["1 dry_run"]);
    await Assert.That(harness.Counted(".held")).IsEquivalentTo(["1 dry_run"]);
    await Assert.That(harness.Warnings).IsEmpty()
      .Because("a dry run records nothing, so the same stream would be named again on every pass");
  }

  [Test]
  public async Task TheValidator_RefusesANegativeBoundOnRepeatsAsync() {
    var validator = new ReceivedStreamResequenceOptionsValidator();

    var zero = validator.Validate(null, new ReceivedStreamResequenceOptions { MaxRepeatsWithoutNewEvents = 0 });
    var negative = validator.Validate(null, new ReceivedStreamResequenceOptions { MaxRepeatsWithoutNewEvents = -1 });

    await Assert.That(zero.Succeeded).IsTrue().Because("zero holds a stream the first time it comes back");
    await Assert.That(negative.Failed).IsTrue();
    await Assert.That(negative.FailureMessage).Contains("Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents");
  }

  [Test]
  public async Task TheTurnkeyPipeline_BindsTheBoundOnRepeatsFromConfigurationAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents"] = "4",
    }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    ReceivedStreamResequenceOptions.AddTo(services);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<ReceivedStreamResequenceOptions>>().Value.MaxRepeatsWithoutNewEvents).IsEqualTo(4);
  }

  [Test]
  public async Task ARequest_WithANegativeBoundOnRepeats_IsRefusedAsync() {
    var request = new ReceivedStreamResequenceRequest { RequestedBy = REQUESTED_BY_TEST, Reason = "a test" };

    await Assert.That(() => (request with { MaxRepeatsWithoutNewEvents = -1 }).Validate()).Throws<ArgumentException>();
    await Assert.That(() => (request with { MaxRepeatsWithoutNewEvents = 0 }).Validate()).ThrowsNothing();
    await Assert.That(() => request.Validate()).ThrowsNothing().Because("without a bound, a run holds nothing");
  }

  private const string REQUESTED_BY_TEST = "operator-1";
}
