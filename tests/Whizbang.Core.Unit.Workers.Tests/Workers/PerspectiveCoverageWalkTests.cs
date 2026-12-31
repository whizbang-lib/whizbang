// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3349: the coverage walk's turns. It runs its statements one after another, rests after its turn and waits when
/// refused, holding no lease meanwhile, and runs on the connection its lease lends it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveCoverageWalk.cs</code-under-test>
public class PerspectiveCoverageWalkTests {
  private const string KIND = "test-walk";
  private static readonly TimeSpan _settle = TimeSpan.FromMinutes(5);

  [Test]
  public async Task AWalk_RunsPageAfterPage_ToTheEndOfTheStoreAsync() {
    var (first, second) = (_gap(1), _gap(3));
    var coordinator = new ScriptedCoordinator(new([first], _at(2)), new([], _at(3)), new([second], null));
    await using var walk = new PerspectiveCoverageWalk(coordinator, new CoverageWalkLimits(), KIND, admission: null);

    var found = await walk.RunAsync(_settle, 10);

    await Assert.That(found.Gaps).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((found.StoppedAt, found.Deferred)).IsEqualTo(((CoverageWalkPosition?)null, false));
    await Assert.That(coordinator.Asked.ConvertAll(q => (q.From, q.MaxGaps, q.SettleWindow)))
      .IsEquivalentTo([(null, 10, _settle), (_at(2), 9, _settle), (_at(3), 9, _settle)], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each page starts where the one before ended and asks for the gaps still wanted");
  }

  [Test]
  public async Task AWalk_StopsAtItsReportCap_AndACapBelowOneIsReadAsOneAsync() {
    var after = _gap(1);
    var coordinator = new ScriptedCoordinator(new CoverageWalkPage([_gap(2)], _at(3)));
    await using var walk = new PerspectiveCoverageWalk(coordinator, new CoverageWalkLimits(), KIND, admission: null);

    var found = await walk.RunAsync(_settle, 0, after);

    await Assert.That(found.Gaps.Count).IsEqualTo(1);
    await Assert.That(found.Deferred).IsFalse();
    await Assert.That((coordinator.Asked.Single().MaxGaps, coordinator.Asked.Single().After)).IsEqualTo((1, after));
  }

  [Test]
  public async Task AWalk_RestsAfterItsTurn_HoldingNoLeaseAsync(CancellationToken cancellationToken) {
    var clock = new ArmedClock();
    var admission = new Admission();
    var coordinator = new ScriptedCoordinator(new([], _at(2)), new([], _at(3)), new([_gap(3)], null));
    await using var walk = new PerspectiveCoverageWalk(coordinator, _limits(queriesPerTurn: 2), KIND, admission, clock);

    var run = walk.RunAsync(_settle, 10, cancellationToken: cancellationToken);
    var rest = await clock.NextArmedAsync(cancellationToken);
    var (askedAtRest, heldAtRest) = (coordinator.Asked.Count, admission.Held);
    clock.Advance(rest);
    var found = await run.WaitAsync(cancellationToken);

    await Assert.That((askedAtRest, heldAtRest)).IsEqualTo((2, 0))
      .Because("after two statements its turn is over, and what rests holds neither a lease nor its connection (#3349)");
    await Assert.That(rest).IsBetween(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)).Because("a wait is half to one and a half times the setting");
    await Assert.That(found.Gaps.Count).IsEqualTo(1);
    await Assert.That((admission.Asked, admission.Held)).IsEqualTo((2, 1))
      .Because("it is admitted again after the rest, and keeps the lease it ends with for what follows the walk");
    await walk.DisposeAsync();
    await Assert.That(admission.Held).IsEqualTo(0);
  }

  [Test]
  public async Task ARefusedWalk_WaitsHoldingNoLease_AndAsksTheSamePageAgainAsync(CancellationToken cancellationToken) {
    var clock = new ArmedClock();
    var admission = new Admission();
    var coordinator = new ScriptedCoordinator(new([], _at(2)), new([], null, Refused: true), new([_gap(2)], null));
    await using var walk = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, admission, clock);

    var run = walk.RunAsync(_settle, 10, cancellationToken: cancellationToken);
    var wait = await clock.NextArmedAsync(cancellationToken);
    var heldWhileWaiting = admission.Held;
    clock.Advance(wait);
    var found = await run.WaitAsync(cancellationToken);

    await Assert.That(heldWhileWaiting).IsEqualTo(0);
    await Assert.That(coordinator.Asked.ConvertAll(q => q.From))
      .IsEquivalentTo([null, _at(2), _at(2)], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a refused page read nothing, so the same page is asked again");
    await Assert.That((found.Gaps.Count, found.Deferred)).IsEqualTo((1, false));
  }

  [Test]
  public async Task AServerTooBusyToAdmitTheWalkAgain_EndsItWithWhatItFound_AndWhereItStoppedAsync(CancellationToken cancellationToken) {
    var clock = new ArmedClock();
    var admission = new Admission { Admits = 1 };
    var coordinator = new ScriptedCoordinator(new CoverageWalkPage([_gap(1)], _at(2)));
    await using var walk = new PerspectiveCoverageWalk(coordinator, _limits(queriesPerTurn: 1), KIND, admission, clock);

    var run = walk.RunAsync(_settle, 10, cancellationToken: cancellationToken);
    clock.Advance(await clock.NextArmedAsync(cancellationToken));
    var found = await run.WaitAsync(cancellationToken);

    await Assert.That(found.Gaps.Count).IsEqualTo(1);
    await Assert.That((found.StoppedAt, found.Deferred)).IsEqualTo((_at(2), true));
  }

  [Test]
  public async Task AServerTooBusyToStart_DefersTheWalk_ReadingNothingAsync() {
    var coordinator = new ScriptedCoordinator();
    await using var walk = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, new Admission { Admits = 0 });

    var found = await walk.RunAsync(_settle, 10, from: _at(7));

    await Assert.That((found.Gaps.Count, found.StoppedAt, found.Deferred)).IsEqualTo((0, _at(7), true));
    await Assert.That(coordinator.Asked).IsEmpty();
  }

  [Test]
  public async Task AWalkWhoseBudgetIsSpent_EndsWithWhatItFound_AndWhereItStoppedAsync() {
    // #3382: each page takes two minutes of a five-minute budget, so the third is the last one read.
    var clock = new ArmedClock();
    var coordinator = new ScriptedCoordinator(new([_gap(1)], _at(2)), new([], _at(3)), new([], _at(4)), new([_gap(5)], null)) {
      OnRead = () => clock.Advance(TimeSpan.FromMinutes(2)),
    };
    await using var walk = new PerspectiveCoverageWalk(
      coordinator, _limits() with { Budget = TimeSpan.FromMinutes(5) }, KIND, admission: null, clock);

    var found = await walk.RunAsync(_settle, 10);

    await Assert.That(found.Gaps).IsEquivalentTo([_gap(1)]).Because("what the walk found is kept");
    await Assert.That((found.StoppedAt, found.Deferred, found.BudgetSpent, found.Queries)).IsEqualTo((_at(4), false, true, 3))
      .Because("the store has more to read, so the next walk goes on from here; no server was too busy (#3382)");
  }

  [Test]
  public async Task AWalkRefusedUntilItsBudgetIsSpent_EndsWhereItStarted_HavingReadNothingAsync() {
    var clock = new ArmedClock();
    var from = _at(7);
    var coordinator = new ScriptedCoordinator(new([], null, Refused: true), new([], null)) {
      OnRead = () => clock.Advance(TimeSpan.FromMinutes(6)),
    };
    // A wait of one tick rounds to none, so a walk that asks again does so without the test waiting.
    var limits = new CoverageWalkLimits { TurnWait = TimeSpan.FromTicks(1), Budget = TimeSpan.FromMinutes(5) };
    await using var walk = new PerspectiveCoverageWalk(coordinator, limits, KIND, admission: null, clock);

    var found = await walk.RunAsync(_settle, 10, from: from);

    await Assert.That((found.BudgetSpent, found.Queries, found.Gaps.Count)).IsEqualTo((true, 0, 0))
      .Because("a walk that waits for another past its budget gives up its turn, as one that reads does (#3382)");
    await Assert.That(ReferenceEquals(found.StoppedAt, from)).IsTrue();
  }

  [Test]
  public async Task AWalkThatEndsTheStoreAsItsBudgetIsSpent_HasEndedTheStoreAsync() {
    var clock = new ArmedClock();
    var coordinator = new ScriptedCoordinator(new CoverageWalkPage([_gap(1)], null)) { OnRead = () => clock.Advance(TimeSpan.FromHours(1)) };
    await using var walk = new PerspectiveCoverageWalk(
      coordinator, _limits() with { Budget = TimeSpan.FromMinutes(5) }, KIND, admission: null, clock);

    var found = await walk.RunAsync(_settle, 10);

    await Assert.That((found.StoppedAt, found.BudgetSpent, found.Queries)).IsEqualTo(((CoverageWalkPosition?)null, false, 1))
      .Because("nothing is left to go on with, however long it took");
  }

  [Test]
  public async Task AWalkWithNoBudget_ReadsToTheEndOfTheStore_HoweverLongItTakesAsync() {
    var clock = new ArmedClock();
    var coordinator = new ScriptedCoordinator(new([], _at(2)), new([], _at(3)), new([], null)) {
      OnRead = () => clock.Advance(TimeSpan.FromHours(1)),
    };
    await using var walk = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, admission: null, clock);

    var found = await walk.RunAsync(_settle, 10);

    await Assert.That((found.StoppedAt, found.BudgetSpent, found.Queries)).IsEqualTo(((CoverageWalkPosition?)null, false, 3));
  }

  [Test]
  public async Task AWalk_RunsOnTheConnectionItsLeaseLends_AndOtherwiseLeavesThePinnedOneAsync() {
    await using var lent = new StubDbConnection();
    await using var pinned = new StubDbConnection();
    var coordinator = new ScriptedCoordinator(new([], null), new([], null), new([], null));

    using (PinnedConnectionContext.Push(pinned)) {
      await using var lending = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, new Admission { Lent = lent });
      _ = await lending.RunAsync(_settle, 10);
      await using var lendingNone = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, new Admission());
      _ = await lendingNone.RunAsync(_settle, 10);
      await using var unadmitted = new PerspectiveCoverageWalk(coordinator, _limits(), KIND, admission: null);
      _ = await unadmitted.RunAsync(_settle, 10);
    }

    await Assert.That(ReferenceEquals(coordinator.Pinned[0], lent)).IsTrue()
      .Because("a walk on its lease's connection takes one of the pool's connections and not two (#3349)");
    await Assert.That(ReferenceEquals(coordinator.Pinned[1], pinned)).IsTrue();
    await Assert.That(ReferenceEquals(coordinator.Pinned[2], pinned)).IsTrue();
  }

  [Test]
  public async Task ACanceledWalk_StopsAsync() {
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();
    await using var walk = new PerspectiveCoverageWalk(new ScriptedCoordinator(), _limits(), KIND, admission: null);

    await Assert.That(async () => await walk.RunAsync(_settle, 10, cancellationToken: canceled.Token)).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task TheLimits_AreReadFromTheOptions_AndNeverBelowOneAsync() {
    await Assert.That(CoverageWalkLimits.From(new StreamIntegrityOptions())).IsEqualTo(new CoverageWalkLimits())
      .Because("a walk given no options runs under their defaults");
    await Assert.That(CoverageWalkLimits.From(new StreamIntegrityOptions {
      MaxCoverageWalkStreamsPerQuery = 0,
      MaxCoverageWalkEventsPerQuery = 0,
      MaxConcurrentCoverageWalks = 0,
      CoverageWalkQueriesPerTurn = 0,
      CoverageWalkTurnWait = TimeSpan.FromSeconds(3),
      CoverageWalkBudgetPerAudit = TimeSpan.FromSeconds(9),
    })).IsEqualTo(new CoverageWalkLimits { StreamsPerQuery = 1, EventsPerQuery = 1, MaxConcurrent = 1, QueriesPerTurn = 1, TurnWait = TimeSpan.FromSeconds(3) });
    await Assert.That(() => CoverageWalkLimits.From(null!)).Throws<ArgumentNullException>();
  }

  private static CoverageWalkLimits _limits(int queriesPerTurn = 20) =>
    new() { QueriesPerTurn = queriesPerTurn, TurnWait = TimeSpan.FromSeconds(10) };

  private static Guid _stream(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");
  private static readonly IReadOnlyList<CoverageWalkHeldType> _none = [];
  private static CoverageWalkPosition _at(int stream) => new(_stream(stream), null, string.Empty, _none);
  private static PerspectiveCoverageGap _gap(int stream) => new() { StreamId = _stream(stream), PerspectiveName = "P", EventCount = 1 };

  /// <summary>Answers the scripted pages in order, recording what was asked and the connection pinned for it.</summary>
  private sealed class ScriptedCoordinator(params CoverageWalkPage[] pages) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<CoverageWalkQuery> Asked { get; } = [];
    public List<DbConnection?> Pinned { get; } = [];
    public Action OnRead { get; init; } = static () => { };

    public Task<CoverageWalkPage> ReadCoverageWalkPageAsync(CoverageWalkQuery query, CancellationToken cancellationToken = default) {
      Asked.Add(query);
      Pinned.Add(PinnedConnectionContext.Current);
      OnRead();
      return Task.FromResult(pages[Asked.Count - 1]);
    }
  }

  private sealed class Admission : IHeavyWorkAdmission {
    public int Admits { get; init; } = int.MaxValue;
    public DbConnection? Lent { get; init; }
    public int Asked { get; private set; }
    public int Held { get; private set; }

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      if (++Asked > Admits) {
        return Task.FromResult<IAsyncDisposable?>(null);
      }
      Held++;
      return Task.FromResult<IAsyncDisposable?>(new Lease(this));
    }

    private sealed class Lease(Admission owner) : IHeavyWorkLease {
      public DbConnection? Connection => owner.Lent;
      public ValueTask DisposeAsync() {
        owner.Held--;
        return ValueTask.CompletedTask;
      }
    }
  }

  /// <summary>A fake clock that reports each timer armed on it, so a test advances past a wait instead of sleeping.</summary>
  private sealed class ArmedClock() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) {
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    public ValueTask<TimeSpan> NextArmedAsync(CancellationToken cancellationToken) => _armed.Reader.ReadAsync(cancellationToken);
  }
}
