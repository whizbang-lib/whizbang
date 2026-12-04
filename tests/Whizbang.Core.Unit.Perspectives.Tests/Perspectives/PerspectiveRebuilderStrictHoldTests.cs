// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Perspectives.RunnerBase;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2788, strict order under a rebuild: a rebuild in place of a perspective that never shows a stale order holds each
/// batch of streams before it writes them (<see cref="IPerspectiveRebuildHolds"/>), so a worker's write cannot land
/// between the rebuild's. Every row write and purge of a held stream carries the hold, on the per-row and the set-based
/// route alike; its cursor is written through the hold, which releases it; a stream that fails is released; a hold lost
/// before the cursor is written fails the stream. A perspective that is not strict takes no hold and writes as before.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRebuilder.cs</code-under-test>
[NotInParallel(nameof(PerspectiveRebuilderStrictHoldTests))]
public class PerspectiveRebuilderStrictHoldTests {
  private const string STRICT = "RbPerspective.StrictHold";
  private const string LOOSE = "RbPerspective.LooseHold";
  private static readonly TimeSpan _holdFor = TimeSpan.FromSeconds(97);

  static PerspectiveRebuilderStrictHoldTests() {
    PerspectiveOrderGuarantees.Register(STRICT, PerspectiveOrderGuarantee.NeverShowsStaleOrder);
    PerspectiveWriteModes.Register(STRICT, declared: null);
    PerspectiveWriteModes.Register(LOOSE, declared: null);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Rebuild_OfAStrictPerspective_HoldsEachBatchBeforeWritingIt_AndEveryWriteCarriesItsHoldAsync(bool setBased) {
    var world = _world(setBased);

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Holds.Taken.Select(t => t.Streams.Length)).IsEquivalentTo([2, 1])
      .Because("one hold per batch of two, taken for the streams the batch writes");
    var holder = world.Holds.Taken[0].Holder;
    await Assert.That(world.Holds.Taken.All(t => t.Holder == holder && t.Perspective == STRICT && t.For == _holdFor)).IsTrue();
    await Assert.That(world.Rows.WriteFences.Count).IsEqualTo(3);
    foreach (var (stream, fence) in world.Rows.WriteFences) {
      await Assert.That(fence).IsEqualTo(new PerspectiveCursorFence(stream, STRICT, world.Holds.GenerationOf(stream), holder))
        .Because("each write of a held stream carries the generation its hold raised, and the hold");
      await Assert.That(world.Holds.IndexOf("take", stream)).IsLessThan(world.Holds.IndexOf("write", stream));
      await Assert.That(world.Holds.IndexOf("write", stream)).IsLessThan(world.Holds.IndexOf("complete", stream));
    }
    await Assert.That(world.Holds.Completed.Select(c => c.Completion.StreamId)).IsEquivalentTo(world.Streams);
    await Assert.That(world.Holds.Completed.All(c => c.Holder == holder)).IsTrue();
    await Assert.That(world.Completer.Completed).IsEmpty().Because("a held stream's cursor is written through its hold");
    await Assert.That(world.Holds.Held).IsEmpty().Because("every hold was released by its cursor's write");
  }

  [Test]
  public async Task Rebuild_InPlaceOfEveryStream_AndTheAuditsRebuildOfOneStream_HoldTheirStreamsAsync() {
    var whole = _world(setBased: false, listStreams: true);
    var audited = _world(setBased: false);

    var wholeResult = await whole.Rebuilder.RebuildInPlaceAsync(STRICT);
    var auditedResult = await audited.Rebuilder.RebuildStreamOfRunAsync(STRICT, audited.Streams[0],
      new RebuildOrigin(Trigger: RebuildTrigger.Requested, RequestedBy: "integrity-audit"));

    await Assert.That(wholeResult.Success).IsTrue().Because(wholeResult.Error ?? "");
    await Assert.That(whole.Holds.Taken.SelectMany(t => t.Streams)).IsEquivalentTo(whole.Streams);
    await Assert.That(auditedResult.Success).IsTrue().Because(auditedResult.Error ?? "");
    await Assert.That(audited.Holds.Taken.SelectMany(t => t.Streams)).IsEquivalentTo([audited.Streams[0]]);
    await Assert.That(audited.Rows.WriteFences.Single().Fence?.Holder).IsEqualTo(audited.Holds.Taken[0].Holder);
  }

  [Test]
  public async Task Rebuild_WithNoRebuildOptionsRegistered_HoldsForTheDefaultTimeoutAsync() {
    var world = _world(setBased: false, rebuildOptions: false);

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Holds.Taken.All(t => t.For == new PerspectiveRebuildOptions().StrictHoldTimeout)).IsTrue();
  }

  [Test]
  public async Task Rebuild_OfAPerspectiveStrictByTheServicesOption_HoldsItsStreamsAsync() {
    var world = _world(setBased: false, serviceGuarantee: PerspectiveOrderGuarantee.NeverShowsStaleOrder);

    var result = await world.Rebuilder.RebuildStreamsAsync(LOOSE, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Holds.Taken.SelectMany(t => t.Streams)).IsEquivalentTo(world.Streams);
  }

  /// <summary>Lock-in: a perspective that is not strict takes no hold, writes unfenced, and writes its cursors as before.</summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Rebuild_OfAPerspectiveThatIsNotStrict_TakesNoHold_AndWritesAsBeforeAsync(bool setBased) {
    var world = _world(setBased);

    var result = await world.Rebuilder.RebuildStreamsAsync(LOOSE, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Holds.Taken).IsEmpty();
    await Assert.That(world.Rows.WriteFences.All(w => w.Fence is null)).IsTrue();
    await Assert.That(world.Completer.Completed.Select(c => c.StreamId)).IsEquivalentTo(world.Streams);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Rebuild_OfAStrictPerspective_WithNoHoldsRegistered_IsRefused_AndWritesNothingAsync(bool nullDefault) {
    var world = _world(setBased: false, holds: false, nullDefault: nullDefault);

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error).Contains(STRICT);
    await Assert.That(result.Error).Contains("hold");
    await Assert.That(world.Rows.Writes).IsEqualTo(0).Because("an unheld rebuild could interleave with a worker's writes");
  }

  [Test]
  public async Task Rebuild_AStreamWhoseHoldWasLostBeforeItsCursor_FailsThatStream_AndKeepsTheOthersAsync() {
    var world = _world(setBased: false);
    world.Holds.LoseAtCompletion.Add(world.Streams[1]);

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(result.Error).Contains(world.Streams[1].ToString());
  }

  [Test]
  public async Task Rebuild_AStreamThatFails_IsReleased_SoAWorkerResumesItAtOnceAsync() {
    var world = _world(setBased: false);
    // Alone in its batch, so that batch has no cursor to write through its hold.
    var failing = world.Streams[2];
    world.Rows.BeforeWrite = id => {
      if (id == failing) {
        throw new InvalidOperationException("the row cannot be written");
      }
    };

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(world.Holds.Released.Select(r => r.Stream)).Contains(failing);
    await Assert.That(world.Holds.Held).IsEmpty().Because("every hold was released or written through");
  }

  [Test]
  public async Task Rebuild_AHeldStreamWithNothingToReplay_IsReleased_NotWrittenThroughItsHoldAsync() {
    var world = _world(setBased: false, emptyStream: true);
    var empty = world.Streams[3];

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Holds.Taken.SelectMany(t => t.Streams)).Contains(empty);
    await Assert.That(world.Holds.Released.Select(r => r.Stream)).IsEquivalentTo([empty])
      .Because("a stream with no position has no cursor to write, so its hold is released on its own");
    await Assert.That(world.Holds.Held).IsEmpty();
  }

  [Test]
  public async Task Rebuild_AStreamTheHoldsDoNotTake_IsWrittenUnheld_AndItsCursorThroughTheCompleterAsync() {
    var world = _world(setBased: true);
    var archived = world.Streams[1];
    world.Holds.NotHeld.Add(archived);

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(world.Rows.WriteFences.Single(w => w.StreamId == archived).Fence).IsNull()
      .Because("a stream archived whole takes no hold: no worker writes its row");
    await Assert.That(world.Completer.Completed.Select(c => c.StreamId)).IsEquivalentTo([archived]);
    await Assert.That(world.Holds.Completed.Select(c => c.Completion.StreamId)).DoesNotContain(archived);
  }

  [Test]
  public async Task Rebuild_AReleaseThatFails_IsLogged_AndTheRebuildStillReportsAsync() {
    var world = _world(setBased: false);
    var failing = world.Streams[2];
    world.Rows.BeforeWrite = id => {
      if (id == failing) {
        throw new InvalidOperationException("the row cannot be written");
      }
    };
    world.Holds.ReleaseFails = true;

    var result = await world.Rebuilder.RebuildStreamsAsync(STRICT, world.Streams);

    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(world.Log.Count(LogLevel.Warning, "could not release its holds")).IsEqualTo(1)
      .Because("the hold lapses at its deadline; the rebuild says so and goes on");
  }

  // ===== Fixtures =====

  private static World _world(bool setBased, bool holds = true, bool listStreams = false,
      PerspectiveOrderGuarantee? serviceGuarantee = null, bool nullDefault = true, bool emptyStream = false, bool rebuildOptions = true) {
    var harness = new RbHarness();
    harness.Events.ReadsInBatches = true;
    harness.Events.ReadsCommitSequencesInBatches = true;
    harness.Rows.ReadsInBatches = true;
    harness.Rows.Prepares = setBased;
    Guid[] streams = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];
    for (var i = 0; i < streams.Length; i++) {
      harness.Events.Add(streams[i], new RbMarked { StreamId = streams[i], Mark = "m" + i });
    }
    if (emptyStream) {
      streams = [.. streams, TrackedGuid.New().Value];
    }
    var recordingHolds = new RecordingHolds();
    var completer = new RecordingCompleter();
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new Registry(harness.Runner));
    services.AddSingleton<IPerspectiveCheckpointCompleter>(completer);
    services.AddSingleton<IDispatcher>(new RebuildEventDispatcherDouble());
    if (rebuildOptions) {
      services.AddSingleton(Options.Create(new PerspectiveRebuildOptions { StreamReadBatchSize = 2, StrictHoldTimeout = _holdFor }));
    }
    services.AddSingleton<IPerspectiveStateSource>(new BatchedPerspectiveStateSource());
    services.AddSingleton(Options.Create(new PerspectiveWorkerOptions {
      OrderGuarantee = serviceGuarantee ?? PerspectiveOrderGuarantee.RepairsAfter,
    }));
    if (holds) {
      services.AddSingleton<IPerspectiveRebuildHolds>(recordingHolds);
    } else if (nullDefault) {
      services.AddSingleton<IPerspectiveRebuildHolds>(NullPerspectiveRebuildHolds.Instance);
    }
    if (setBased) {
      services.AddScoped<IPerspectiveWriteSink>(_ => new RowsSink(harness.Rows));
    }
    if (listStreams) {
      services.AddSingleton<IEventStoreQuery>(new StreamsQuery(streams));
    }
    var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), new TypedLog(harness.Log));
    // The write log interleaves with the holds' own, so a write is ordered against its hold and its cursor.
    harness.Rows.BeforeWrite = id => recordingHolds.Log.Add(("write", id));
    return new World(rebuilder, streams, harness.Rows, recordingHolds, completer, harness.Log);
  }

  private sealed record World(
    PerspectiveRebuilder Rebuilder, Guid[] Streams, RbRows Rows, RecordingHolds Holds, RecordingCompleter Completer, RbLog Log);

  /// <summary>Holds that raise a generation per take and record every take, cursor write and release, in order.</summary>
  private sealed class RecordingHolds : IPerspectiveRebuildHolds {
    private readonly Dictionary<Guid, long> _generations = [];

    public List<(string Perspective, Guid[] Streams, Guid Holder, TimeSpan For)> Taken { get; } = [];
    public List<(PerspectiveCursorCompletion Completion, Guid Holder)> Completed { get; } = [];
    public List<(Guid Stream, Guid Holder)> Released { get; } = [];
    public HashSet<Guid> Held { get; } = [];
    public HashSet<Guid> LoseAtCompletion { get; } = [];
    /// <summary>Streams a take leaves out, as it leaves out a stream archived whole.</summary>
    public HashSet<Guid> NotHeld { get; } = [];
    public bool ReleaseFails { get; set; }
    public List<(string Step, Guid Stream)> Log { get; } = [];

    public long GenerationOf(Guid stream) => _generations[stream];

    public int IndexOf(string step, Guid stream) => Log.FindIndex(l => l.Step == step && l.Stream == stream);

    public Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
        string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken = default) {
      Taken.Add((perspectiveName, [.. streamIds], holder, holdFor));
      var taken = new Dictionary<Guid, long>();
      foreach (var stream in streamIds.Where(s => !NotHeld.Contains(s))) {
        _generations[stream] = _generations.GetValueOrDefault(stream, 6) + 1;
        taken[stream] = _generations[stream];
        Held.Add(stream);
        Log.Add(("take", stream));
      }
      return Task.FromResult<IReadOnlyDictionary<Guid, long>>(taken);
    }

    public Task<IReadOnlyList<Guid>> CompleteAsync(
        IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken = default) {
      var lost = new List<Guid>();
      foreach (var completion in completions) {
        Held.Remove(completion.StreamId);
        if (LoseAtCompletion.Contains(completion.StreamId)) {
          lost.Add(completion.StreamId);
          continue;
        }
        Completed.Add((completion, holder));
        Log.Add(("complete", completion.StreamId));
      }
      return Task.FromResult<IReadOnlyList<Guid>>(lost);
    }

    public Task ReleaseAsync(string perspectiveName, IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken = default) {
      if (ReleaseFails) {
        throw new InvalidOperationException("the release could not be written");
      }
      foreach (var stream in streamIds) {
        Held.Remove(stream);
        Released.Add((stream, holder));
      }
      return Task.CompletedTask;
    }
  }

  /// <summary>A write sink over the test rows.</summary>
  private sealed class RowsSink(RbRows rows) : IPerspectiveWriteSink {
    public Task<IReadOnlyList<PerspectiveWriteOutcome>> WriteAsync(
        IReadOnlyList<PendingPerspectiveWrite> writes, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<PerspectiveWriteOutcome>>([.. writes.Select(rows.ApplyPrepared)]);
  }

  private sealed class StreamsQuery(IReadOnlyList<Guid> streamIds) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query =>
      streamIds.Select(id => new EventStoreRecord {
        Id = TrackedGuid.New(),
        StreamId = id,
        AggregateId = id,
        AggregateType = "Test",
        Version = 1,
        EventType = "TestEvent",
        EventData = JsonElement.Parse("{}"),
        Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
      }).AsQueryable();

    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query.Where(e => e.StreamId == streamId);

    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query.Where(e => e.EventType == eventType);
  }

  private sealed class RecordingCompleter : IPerspectiveCheckpointCompleter {
    public List<PerspectiveCursorCompletion> Completed { get; } = [];

    public Task CompleteAsync(IReadOnlyList<PerspectiveCursorCompletion> completions, CancellationToken cancellationToken = default) {
      Completed.AddRange(completions);
      return Task.CompletedTask;
    }
  }

  private sealed class TypedLog(RbLog inner) : ILogger<PerspectiveRebuilder> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => inner.Log(logLevel, eventId, state, exception, formatter);
  }

  private sealed class Registry(IPerspectiveRunner runner) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => runner;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }
}
