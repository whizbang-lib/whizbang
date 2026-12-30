// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #3379: the disposition step has several streams in flight. Only sending their objects to storage overlaps, up to
/// <see cref="StreamLifecycleOptions.MaxStreamsInFlight"/>; everything that reaches the database runs one call after another,
/// so the step needs no more connections than it did for one stream. Each stream keeps its order, a failure stays its own,
/// and a pass that stops leaves a stream disposed of or untouched. Every wait is on a stream's own signal.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
public class StreamDispositionConcurrencyTests {
  private const string POLICY_TYPE = "Shop.Order";
  private const int BACKOFF_SECONDS = 300;
  private static readonly DateTimeOffset _now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

  private static Guid _stream(int n) => new($"0192f1a0-0000-7000-8000-{n:D12}");

  private static DueStreamDisposition[] _due(int count) =>
    [.. Enumerable.Range(1, count).Select(n => new DueStreamDisposition(_stream(n), StreamDispositionReadiness.Ready))];

  /// <summary>Counts the calls that would hold the database at one moment; every fake that stands for one enters it.</summary>
  private sealed class Database {
    private int _using;

    public int Most { get; private set; }
    public int Calls { get; private set; }

    public async Task<T> UseAsync<T>(Func<T> call) {
      Most = Math.Max(Most, Interlocked.Increment(ref _using));
      Calls++;
      await Task.Yield();
      try {
        return call();
      } finally {
        Interlocked.Decrement(ref _using);
      }
    }
  }

  private sealed class Ledger(Database database, List<string> log, IReadOnlyList<DueStreamDisposition> due) : IStreamDispositionLedger {
    public IReadOnlyList<StreamPolicyCandidate> Candidates { get; init; } = [];
    public IReadOnlyList<UnclosedRun> Unclosed { get; init; } = [];
    public List<(Guid Stream, DateTimeOffset? Due)> Moved { get; } = [];
    public Exception? MoveFailure { get; init; }
    public int Kept { get; private set; }
    public int LetGo { get; private set; }

    public IAsyncDisposable KeepConnectionOpen() {
      Kept++;
      return new Keeper(this);
    }

    public Task<int> DeclareRunStreamsAsync(IReadOnlyList<RunStreamDeclaration> runs, IReadOnlyList<RunStreamEvent> events, int batchSize,
        DateTimeOffset now, CancellationToken cancellationToken = default) => database.UseAsync(() => 0);

    public Task<int> ScheduleAsync(TimeSpan grace, int limit, DateTimeOffset now, CancellationToken cancellationToken = default) =>
      database.UseAsync(() => 0);

    public Task<IReadOnlyList<DueStreamDisposition>> GetDueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
      database.UseAsync(() => due);

    public Task<IReadOnlyList<StreamCursorPosition>> GetCursorsAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      database.UseAsync<IReadOnlyList<StreamCursorPosition>>(() => []);

    public Task SetDueAsync(Guid streamId, DateTimeOffset? due, CancellationToken cancellationToken = default) => database.UseAsync(() => {
      if (MoveFailure is not null) {
        throw MoveFailure;
      }
      log.Add($"{(due is null ? "clear" : "defer")}:{_number(streamId)}");
      Moved.Add((streamId, due));
      return 0;
    });

    public Task<IReadOnlyList<StreamPolicyCandidate>> GetPolicyCandidatesAsync(
        IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, int limit, CancellationToken cancellationToken = default) => database.UseAsync(() => {
          log.Add("pick");
          return Candidates;
        });

    public Task<IReadOnlyList<UnclosedRun>> GetUnclosedRunsAsync(
        IReadOnlyList<StreamEndOfLifePolicy> policies, DateTimeOffset now, TimeSpan grace, int limit, CancellationToken cancellationToken = default) =>
      database.UseAsync(() => Unclosed);

    public Task<IReadOnlyDictionary<Guid, StreamDispositionReadiness>> GetReadinessAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      database.UseAsync<IReadOnlyDictionary<Guid, StreamDispositionReadiness>>(() => streamIds.Distinct().ToDictionary(s => s, _ => StreamDispositionReadiness.Ready));

    public Task<bool> SealIfUnchangedAsync(Guid streamId, long lastVersion, string reason, DateTimeOffset now, CancellationToken cancellationToken = default) =>
      database.UseAsync(() => true);

    public Task SetTruncatedThroughAsync(Guid streamId, long throughVersion, CancellationToken cancellationToken = default) => database.UseAsync(() => {
      log.Add($"floor:{_number(streamId)}");
      return 0;
    });

    private sealed class Keeper(Ledger owner) : IAsyncDisposable {
      public ValueTask DisposeAsync() {
        owner.LetGo++;
        return ValueTask.CompletedTask;
      }
    }
  }

  private static int _number(Guid stream) => int.Parse(stream.ToString()[^12..], System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>An archive store whose uploads a test ends one by one.</summary>
  private sealed class Store(Database database, List<string> log) : IArchiveUploadAhead {
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _ends = [];
    private readonly List<(int Count, TaskCompletionSource Reached)> _waits = [];
    private int _sending;

    public List<int> Sent { get; } = [];
    public int MostSending { get; private set; }
    public List<int> WrittenWhole { get; } = [];
    public HashSet<int> NoUploadFor { get; init; } = [];
    public string WriteStatus { get; init; } = ArchiveStatus.ARCHIVED;

    /// <summary>Completes once <paramref name="count"/> uploads have begun.</summary>
    public Task BegunAsync(int count) {
      lock (_lock) {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Sent.Count >= count) {
          reached.SetResult();
        } else {
          _waits.Add((count, reached));
        }
        return reached.Task;
      }
    }

    public void End(int stream, Exception? failure = null) {
      var end = _endOf(_stream(stream));
      if (failure is null) {
        end.SetResult();
      } else {
        end.SetException(failure);
      }
    }

    private TaskCompletionSource _endOf(Guid stream) {
      lock (_lock) {
        if (!_ends.TryGetValue(stream, out var end)) {
          _ends[stream] = end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return end;
      }
    }

    private async Task _sendAsync(Guid stream, CancellationToken cancellationToken) {
      lock (_lock) {
        Sent.Add(_number(stream));
        MostSending = Math.Max(MostSending, ++_sending);
        foreach (var (count, reached) in _waits) {
          if (Sent.Count >= count) {
            reached.TrySetResult();
          }
        }
      }
      try {
        await _endOf(stream).Task.WaitAsync(cancellationToken);
      } finally {
        lock (_lock) {
          _sending--;
        }
      }
    }

    public Task<ArchiveUpload?> ReadForUploadAsync(Guid streamId, CancellationToken cancellationToken = default) => database.UseAsync(() => {
      log.Add($"read:{_number(streamId)}");
      return NoUploadFor.Contains(_number(streamId)) ? null : (ArchiveUpload?)new Upload(this, streamId);
    });

    public Task<ArchiveWriteResult> WriteAsync(ArchiveUpload upload, CancellationToken cancellationToken = default) => database.UseAsync(() => {
      log.Add($"move:{_number(upload.StreamId)}");
      return new ArchiveWriteResult(WriteStatus, 1, 1, null, 1);
    });

    public Task<ArchiveWriteResult> WriteAsync(ArchiveBatch batch, CancellationToken cancellationToken = default) => database.UseAsync(() => {
      log.Add($"write:{_number(batch.StreamId)}");
      WrittenWhole.Add(_number(batch.StreamId));
      return new ArchiveWriteResult(WriteStatus, 1, 1, null, 1);
    });

    public async IAsyncEnumerable<ArchivedEvent> ReadAsync(Guid streamId, long fromVersion = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }

    public Task<ArchiveRestoreResult> RestoreAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<long> DeleteAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    private sealed class Upload(Store store, Guid stream) : ArchiveUpload(stream) {
      public override Task SendAsync(CancellationToken cancellationToken) => store._sendAsync(StreamId, cancellationToken);
    }
  }

  /// <summary>A hook with state of its own, registered per scope: what it saw before must be what it sees after.</summary>
  private sealed class ScopedHook(Database database, List<string> log, List<(Guid? Before, Guid? After)> seen) : IDestructionHook, IDisposable {
    private Guid? _before;

    public async ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) =>
      await database.UseAsync(() => {
        _before = context.StreamId;
        log.Add($"before:{_number(context.StreamId!.Value)}");
        return DestructionResult.Proceed();
      });

    public async ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) =>
      _ = await database.UseAsync(() => {
        seen.Add((_before, context.StreamId));
        log.Add($"after:{_number(context.StreamId!.Value)}");
        return 0;
      });

    public void Dispose() => log.Add($"scope:{(_before is { } stream ? _number(stream) : 0)}");
  }

  private sealed class Truncator(Database database, List<string> log) : IStreamPrefixTruncator {
    public Task<StreamTruncateResult> TruncateAsync(Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("a policy names its reason");

    public Task<StreamTruncateResult> TruncateAsync(Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      database.UseAsync(() => {
        log.Add($"cut:{_number(streamId)}");
        return new StreamTruncateResult("truncated", 3);
      });
  }

  private sealed class ListLogger : ILogger<StreamDispositionStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed record Harness(List<string> Log, Database Database, Ledger Ledger, Store Store, ListLogger Logger, List<(Guid? Before, Guid? After)> Hooked, IServiceProvider Services) {
    public Task RunAsync(CancellationToken cancellationToken = default) =>
      new StreamDispositionStep(new FakeTimeProvider(_now), Logger).RunAsync(Services, cancellationToken);
  }

  private static Harness _harness(IReadOnlyList<DueStreamDisposition> due, int limit, Func<Database, List<string>, Store>? store = null,
      IReadOnlyList<StreamPolicyCandidate>? candidates = null, IReadOnlyList<UnclosedRun>? unclosed = null, Exception? moveFailure = null) {
    var log = new List<string>();
    var database = new Database();
    var ledger = new Ledger(database, log, due) { Candidates = candidates ?? [], Unclosed = unclosed ?? [], MoveFailure = moveFailure };
    var archive = store?.Invoke(database, log) ?? new Store(database, log);
    var hooked = new List<(Guid? Before, Guid? After)>();
    var lifecycle = new StreamLifecycleOptions { MaxStreamsInFlight = limit, Enabled = candidates is not null || unclosed is not null };
    lifecycle.Types[POLICY_TYPE] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(30), KeepTailVersions = 5 };
    var services = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(ledger)
      .AddSingleton<IArchiveStore>(archive)
      .AddSingleton<IStreamPrefixTruncator>(new Truncator(database, log))
      .AddScoped<IDestructionHook>(_ => new ScopedHook(database, log, hooked))
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = BACKOFF_SECONDS }))
      .BuildServiceProvider();
    return new Harness(log, database, ledger, archive, new ListLogger(), hooked, services);
  }

  // A run that ended without reaching the signal fails the assertions that follow, instead of leaving the test to wait.
  private static Task<Task> _untilAsync(Task signal, Task run) => Task.WhenAny(signal, run);

  [Test]
  public async Task Uploads_OverlapUpToTheLimit_AndTheNextStreamStartsOnlyWhenOneEndsAsync() {
    var h = _harness(_due(5), limit: 3);

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(3), run);

    await Assert.That(h.Store.Sent).IsEquivalentTo([1, 2, 3], CollectionOrdering.Matching).Because("the oldest streams start first");
    await Assert.That(run.IsCompleted).IsFalse();
    await Assert.That(h.Log.Where(l => l.StartsWith("move", StringComparison.Ordinal))).IsEmpty().Because("nothing moves before its objects are in storage");

    h.Store.End(2);
    await _untilAsync(h.Store.BegunAsync(4), run);
    await Assert.That(h.Log).Contains("move:2").Because("a stream leaves as soon as its own upload ends, whatever started before it");
    await Assert.That(h.Log).DoesNotContain("move:1");

    foreach (var stream in (int[])[1, 3, 4, 5]) {
      h.Store.End(stream);
    }
    await run;

    await Assert.That(h.Store.MostSending).IsEqualTo(3);
    await Assert.That(h.Ledger.Moved.Select(m => m.Stream)).IsEquivalentTo(_due(5).Select(d => d.StreamId));
    await Assert.That(h.Ledger.Moved.All(m => m.Due is null)).IsTrue();
    await Assert.That(h.Store.WrittenWhole).IsEmpty();
  }

  [Test]
  public async Task HoweverManyStreamsAreInFlight_TheDatabaseIsUsedByOneCallAtATime_OnTheOneKeptConnectionAsync() {
    var h = _harness(_due(12), limit: 6);
    foreach (var stream in Enumerable.Range(1, 12)) {
      h.Store.End(stream);
    }

    await h.RunAsync();

    await Assert.That(h.Database.Calls).IsGreaterThan(12 * 5).Because("precondition: every stream reached the database several times");
    await Assert.That(h.Database.Most).IsEqualTo(1).Because("a pool that allows this step one connection is never asked for a second");
    await Assert.That((h.Ledger.Kept, h.Ledger.LetGo)).IsEqualTo((1, 1)).Because("the connection is kept for the run and let go with it");
  }

  [Test]
  public async Task EachStream_KeepsItsOwnOrder_AndAScopeOfItsOwnFromItsHookToItsRecordAsync() {
    var h = _harness(_due(3), limit: 3);

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(3), run);
    foreach (var stream in (int[])[3, 1, 2]) {
      h.Store.End(stream);
    }
    await run;

    foreach (var n in Enumerable.Range(1, 3)) {
      await Assert.That(h.Log.Where(l => l.EndsWith($":{n}", StringComparison.Ordinal)))
        .IsEquivalentTo([$"before:{n}", $"read:{n}", $"move:{n}", $"clear:{n}", $"after:{n}", $"scope:{n}"], CollectionOrdering.Matching);
    }
    await Assert.That(h.Hooked.All(s => s.Before == s.After)).IsTrue()
      .Because("a hook registered per scope that remembers its stream must not be shared by two streams in flight");
  }

  [Test]
  public async Task AnUploadThatFails_DefersItsStreamOnly_AndNothingOfItMovesAsync() {
    var h = _harness(_due(3), limit: 3);

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(3), run);
    h.Store.End(2, new ArchiveObjectStoreException("storage down"));
    h.Store.End(1);
    h.Store.End(3);
    await run;

    await Assert.That(h.Log).DoesNotContain("move:2");
    await Assert.That(h.Log).Contains("scope:2").Because("its scope ends with it");
    await Assert.That(h.Ledger.Moved).IsEquivalentTo([
      (_stream(1), null), (_stream(2), (DateTimeOffset?)_now.AddSeconds(BACKOFF_SECONDS)), (_stream(3), null)]);
    await Assert.That(h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(_stream(2).ToString(), StringComparison.Ordinal))).IsEqualTo(1);
  }

  [Test]
  public async Task AnArchiveRefusedAfterItsUpload_IsDeferred_AndNotAnnouncedAsync() {
    var h = _harness(_due(1), limit: 2, (database, log) => new Store(database, log) { WriteStatus = ArchiveStatus.BLOCKED });
    h.Store.End(1);

    await h.RunAsync();

    await Assert.That(h.Log).IsEquivalentTo(["before:1", "read:1", "move:1", "defer:1", "scope:1"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStreamTheStoreHasNoUploadFor_IsWrittenAsBeforeAsync() {
    var h = _harness(_due(2), limit: 2, (database, log) => new Store(database, log) { NoUploadFor = [1] });
    h.Store.End(2);

    await h.RunAsync();

    await Assert.That(h.Store.WrittenWhole).IsEquivalentTo([1]);
    await Assert.That(h.Store.Sent).IsEquivalentTo([2]);
    await Assert.That(h.Ledger.Moved.Count(m => m.Due is null)).IsEqualTo(2);
  }

  [Test]
  public async Task ALimitOfOne_DisposesOfOneStreamAtATime_ReadingNothingAheadAsync() {
    var h = _harness(_due(2), limit: 1);

    await h.RunAsync();

    await Assert.That(h.Log.Where(l => !l.StartsWith("scope", StringComparison.Ordinal))).IsEquivalentTo(
      ["before:1", "write:1", "clear:1", "after:1", "before:2", "write:2", "clear:2", "after:2"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStreamOfferedAgainWhileItIsInFlight_WaitsForItselfAsync() {
    var h = _harness([.. _due(1), .. _due(2)], limit: 3);

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(1), run);
    h.Store.End(1);
    h.Store.End(2);
    await run;

    await Assert.That(h.Log.Where(l => l.EndsWith(":1", StringComparison.Ordinal) && !l.StartsWith("scope", StringComparison.Ordinal))).IsEquivalentTo(
      ["before:1", "read:1", "move:1", "clear:1", "after:1", "before:1", "read:1", "move:1", "clear:1", "after:1"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task AVersionCapCutAndTheEndOfTheSameStream_NeverOverlap_AndPoliciesWaitForTheDueStreamsAsync() {
    var cut = new StreamPolicyCandidate(_stream(7), POLICY_TYPE, StreamEndOfLifeTrigger.VersionCap, 9, 4);
    var ended = new UnclosedRun(new StreamPolicyCandidate(_stream(7), POLICY_TYPE, StreamEndOfLifeTrigger.IdleTtl, 9, null), UnclosedRunState.Ended);
    var h = _harness(_due(2), limit: 4, candidates: [cut], unclosed: [ended]);

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(2), run);
    await Assert.That(h.Log).DoesNotContain("pick").Because("a due stream still in flight could be picked again");
    h.Store.End(1);
    h.Store.End(2);
    h.Store.End(7);
    await run;

    await Assert.That(h.Log.IndexOf("pick")).IsGreaterThan(h.Log.IndexOf("clear:2")).And.IsGreaterThan(h.Log.IndexOf("clear:1"));
    await Assert.That(h.Log.Where(l => l.EndsWith(":7", StringComparison.Ordinal) && !l.StartsWith("scope", StringComparison.Ordinal))).IsEquivalentTo(
      ["cut:7", "floor:7", "before:7", "read:7", "move:7", "clear:7", "after:7"], CollectionOrdering.Matching);
  }

  [Test]
  public async Task ACanceledPass_MovesNoStreamWhoseUploadIsUnderWay_AndEndsTheirScopesAsync() {
    using var stop = new CancellationTokenSource();
    var h = _harness(_due(4), limit: 3);

    var run = h.RunAsync(stop.Token);
    await _untilAsync(h.Store.BegunAsync(3), run);
    await stop.CancelAsync();

    await Assert.That(() => run).Throws<OperationCanceledException>();
    await Assert.That(h.Log.Where(l => l.StartsWith("move", StringComparison.Ordinal))).IsEmpty();
    await Assert.That(h.Ledger.Moved).IsEmpty().Because("a shutdown is not a failure to defer, so each stream is offered again as it was");
    await Assert.That(h.Log.Where(l => l.StartsWith("scope", StringComparison.Ordinal))).IsEquivalentTo(["scope:1", "scope:2", "scope:3"]);
    await Assert.That(h.Store.Sent).IsEquivalentTo([1, 2, 3]);
  }

  [Test]
  public async Task APassThatFails_WaitsForTheUploadsUnderWay_BeforeItEndsAsync() {
    // Stream 2's upload fails and it cannot be deferred either, so the pass fails while 1 and 3 are still being sent.
    var h = _harness(_due(3), limit: 3, moveFailure: new InvalidOperationException("ledger down"));

    var run = h.RunAsync();
    await _untilAsync(h.Store.BegunAsync(3), run);
    h.Store.End(2, new ArchiveObjectStoreException("storage down"));
    h.Store.End(1);
    await Assert.That(run.IsCompleted).IsFalse().Because("stream 3 is still being sent, and its scope must outlive that");
    h.Store.End(3);

    await Assert.That(() => run).Throws<InvalidOperationException>();
    await Assert.That(h.Log.Where(l => l.StartsWith("scope", StringComparison.Ordinal))).IsEquivalentTo(["scope:1", "scope:2", "scope:3"]);
  }
}
