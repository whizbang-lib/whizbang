// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3496: the coverage half of one audit: how much of the full pass it reads, that the new events and the open list have
/// their turn at every audit, and which listed pairs a walk that stopped early has judged.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveCoverageVerifier.cs</code-under-test>
public class PerspectiveCoverageVerifierTests {
  private static readonly DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _settle = TimeSpan.FromMinutes(60);

  [Test]
  public async Task AnAudit_ReadsItsPartOfTheFullPass_ThenTheNewEvents_ThenTheOpenListAsync() {
    var host = new Host();
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    host.Store.Intakes.Enqueue(new CoverageIntake(2000, 3, 60, More: true));
    host.Store.Intakes.Enqueue(new CoverageIntake(5, 0, 65, More: false));
    host.Store.Listed[_stream(1)] = "P";
    host.Pages.Enqueue(new CoverageWalkPage([_gap(1)], null) { EventsRead = 10 });
    host.Pages.Enqueue(new CoverageWalkPage([_gap(1)], null));

    var run = await host.RunAsync();

    await Assert.That(string.Join(" ", host.Store.Calls)).IsEqualTo("open record take take list settle")
      .Because("what the pass and the new events put on the list is judged and reported by the same audit");
    await Assert.That(run.Listed!.Gaps.Single().StreamId).IsEqualTo(_stream(1));
    await Assert.That((run.NewEvents, run.Queries, run.PassPairsFound)).IsEqualTo((2005L, 4, 1L));
    await Assert.That(run.PassCompletedFrom).IsEqualTo(_now.AddHours(-1));
    await Assert.That(host.Asked.ConvertAll(q => (q.JudgedThrough, q.Streams?.Count))).IsEquivalentTo([(40L, null), ((long?)65L, (int?)1)], CollectionOrdering.Matching);
  }

  [Test]
  public async Task AVerifiedStoreWithNothingNew_IsNotWalkedAsync() {
    var host = new Host();

    var run = await host.RunAsync();

    await Assert.That(host.Asked).IsEmpty().Because("no pass is due and the list is empty");
    await Assert.That((run.Listed!.Gaps.Count, run.Listed.StoppedAt, run.PassCompletedFrom)).IsEqualTo((0, null, null));
  }

  [Test]
  [Arguments(1_000, 0, 1, 84)]        // an hour into the day, with an hour to the next audit: 2/24 of the store
  [Arguments(1_000, 50, 1, 34)]       // what the pass has read counts
  [Arguments(1_000, 900, 1, 1)]       // ahead of its period, it still reads one page
  [Arguments(1_000, 900, 23, long.MaxValue)]   // the last audit before the period ends reads the rest, whatever the estimate
  [Arguments(0, 0, 1, long.MaxValue)]          // no estimate to spread
  public async Task AFullPass_ReadsTheShareOfTheStoreThePeriodAsksForAsync(long estimated, long read, int hoursAgo, long due) {
    var pass = _pass(estimated, read, hoursAgo);

    await Assert.That(PerspectiveCoverageVerifier.EventsDue(pass, TimeSpan.FromHours(24), TimeSpan.FromHours(1), _now)).IsEqualTo(due);
    await Assert.That(PerspectiveCoverageVerifier.EventsDue(pass with { Urgent = true }, TimeSpan.FromHours(24), TimeSpan.FromHours(1), _now))
      .IsEqualTo(long.MaxValue).Because("the first pass and one asked for are not spread");
  }

  [Test]
  public async Task APass_StopsOnceItsShareIsRead_AndGoesOnFromTheStepRecordedAsync() {
    var host = new Host(passPages: 9);
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 240)));   // 20 events are due
    host.Pages.Enqueue(new CoverageWalkPage([], _at(3)) { EventsRead = 12 });
    host.Pages.Enqueue(new CoverageWalkPage([], _at(5)) { EventsRead = 12 });

    var run = await host.RunAsync();

    await Assert.That(host.Asked.ConvertAll(q => q.From!.StreamId)).IsEquivalentTo([_stream(2), _stream(3)], CollectionOrdering.Matching);
    await Assert.That(host.Store.Recorded.ConvertAll(r => r.Step)).IsEquivalentTo([7L, 8L], CollectionOrdering.Matching);
    await Assert.That(run.PassCompletedFrom).IsNull();
    await Assert.That(host.Store.Calls).Contains("take");
  }

  [Test]
  public async Task APassAnotherInstanceMoved_IsLeftToItAsync() {
    var host = new Host(passPages: 0);
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    host.Pages.Enqueue(new CoverageWalkPage([], _at(3)));

    var run = await host.RunAsync();

    await Assert.That(host.Store.Recorded.Count).IsEqualTo(1);
    await Assert.That((run.PassCompletedFrom, run.Listed is null)).IsEqualTo((null, false)).Because("the rest of the audit goes on");
  }

  [Test]
  public async Task AFullPass_LeavesTheRestOfTheAuditItsTimeAsync() {
    var host = new Host(passPages: 99) { PageTakes = TimeSpan.FromMinutes(2) };
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    host.Store.Listed[_stream(1)] = "P";
    for (var page = 2; page < 9; page++) {
      host.Pages.Enqueue(new CoverageWalkPage([], _at(page)));
    }

    var run = await host.RunAsync();

    await Assert.That(host.Store.Recorded.Count).IsEqualTo(2).Because("three quarters of five minutes are two pages of two minutes");
    await Assert.That(run.Listed).IsNotNull().Because("the open list is judged at every audit, however large the store is");
    await Assert.That(host.Asked[^1].Streams).IsNotNull();
  }

  [Test]
  public async Task AnOnDemandAudit_AsksForAPassNow_AndEveryAuditSaysWhenOneIsDueAsync() {
    var host = new Host();

    await host.RunAsync(fullPassNow: true);

    await Assert.That(host.Store.Opened.Single()).IsEqualTo(
      new CoverageVerificationRequest(_now, TimeSpan.FromHours(24), TimeSpan.FromMinutes(30), true));
  }

  [Test]
  public async Task AVerificationThatCannotStartYet_IsAskedAgain_AndLeftToTheNextAuditAsync() {
    var host = new Host { OpenTakes = TimeSpan.FromMinutes(1) };
    for (var ask = 0; ask < 9; ask++) {
      host.Store.States.Enqueue(null);
    }

    var run = await host.RunAsync();

    await Assert.That(string.Join(" ", host.Store.Calls)).IsEqualTo("open open").Because("a quarter of the audit's time is spent on it at most");
    await Assert.That((run.Listed, run.Deferred)).IsEqualTo((null, false));
  }

  [Test]
  public async Task ABusyServer_EndsTheAuditWhereItIs_AndSaysSoAsync() {
    var atOpen = new Host(admits: 0);
    var inThePass = new Host(passPages: 9, admits: 1);
    inThePass.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    inThePass.Pages.Enqueue(new CoverageWalkPage([], _at(3)));
    var inTheIntake = new Host(admits: 1);
    inTheIntake.Store.Intakes.Enqueue(new CoverageIntake(2000, 0, 60, More: true));
    var inTheList = new Host(admits: 1);
    inTheList.Store.Listed[_stream(1)] = "P";
    inTheList.Store.Listed[_stream(2)] = "P";
    inTheList.Pages.Enqueue(new CoverageWalkPage([_gap(1)], _at(2)));

    var (open, pass, intake, list) = (await atOpen.RunAsync(), await inThePass.RunAsync(), await inTheIntake.RunAsync(), await inTheList.RunAsync());

    await Assert.That((open.Deferred, open.Listed)).IsEqualTo((true, null));
    await Assert.That((pass.Deferred, pass.Listed, string.Join(" ", inThePass.Store.Calls))).IsEqualTo((true, null, "open record"));
    await Assert.That((intake.Deferred, intake.Listed, intake.NewEvents)).IsEqualTo((true, null, 2000L));
    await Assert.That((list.Deferred, list.Listed!.Gaps.Count, list.Listed.StoppedAt)).IsEqualTo((true, 1, _at(2)))
      .Because("the gaps judged before the server was busy are reported, and the next audit goes on from there");
    await Assert.That(inTheList.Store.Settled.Single().Judged).IsEquivalentTo([_stream(1)]);
  }

  [Test]
  public async Task TheList_IsJudgedPageByPage_AndKeepsWhatIsAGapOrWaitsAsync() {
    var host = new Host(streamsPerQuery: 2);
    foreach (var stream in Enumerable.Range(1, 5)) {
      host.Store.Listed[_stream(stream)] = "P";
    }
    host.Pages.Enqueue(new CoverageWalkPage([_gap(1)], null));
    host.Pages.Enqueue(new CoverageWalkPage([], null) { Waiting = [new(_stream(3), "P")] });
    host.Pages.Enqueue(new CoverageWalkPage([], null));

    var run = await host.RunAsync();

    await Assert.That(host.Asked.ConvertAll(q => q.Streams!.Count)).IsEquivalentTo([2, 2, 1], CollectionOrdering.Matching);
    await Assert.That(host.Store.Listed.Keys).IsEquivalentTo([_stream(1), _stream(3)]);
    await Assert.That((run.Listed!.Gaps.Count, run.Listed.StoppedAt)).IsEqualTo((1, null));
  }

  [Test]
  public async Task AReportCapThatFills_LeavesTheStreamItEndedIn_AndTheNextAuditGoesOnThereAsync() {
    var host = new Host();
    foreach (var stream in Enumerable.Range(1, 4)) {
      host.Store.Listed[_stream(stream)] = "P";
    }
    host.Pages.Enqueue(new CoverageWalkPage([_gap(2)], null));
    host.Pages.Enqueue(new CoverageWalkPage([_gap(4)], null));

    var capped = await host.RunAsync(maxGaps: 1);
    var next = await host.RunAsync(maxGaps: 9, after: _gap(2));

    await Assert.That((capped.Listed!.Gaps.Count, capped.Listed.StoppedAt)).IsEqualTo((1, null));
    await Assert.That(host.Store.Settled.ConvertAll(s => string.Join(",", s.Judged.Select(_number)))).IsEquivalentTo(["1", "3,4"], CollectionOrdering.Matching)
      .Because("the walk judged nothing past the gap that filled the report, and asked nothing of the stream it resumed in before that gap");
    await Assert.That(host.Store.Listed.Keys.Select(_number)).IsEquivalentTo([2, 4]);
    await Assert.That((next.Listed!.Gaps.Count, host.Asked[1].After!.StreamId)).IsEqualTo((1, _stream(2)));
  }

  [Test]
  public async Task AWalkThatRunsOutOfTimeInAStream_LeavesIt_AndOneResumedInsideItDoesNotRemoveItAsync() {
    var host = new Host(streamsPerQuery: 2) { PageTakes = TimeSpan.FromMinutes(6) };
    foreach (var stream in Enumerable.Range(1, 4)) {
      host.Store.Listed[_stream(stream)] = "P";
    }
    var inside = new CoverageWalkPosition(_stream(2), 50, string.Empty, []);
    host.Pages.Enqueue(new CoverageWalkPage([], inside));
    host.Pages.Enqueue(new CoverageWalkPage([], null));

    var first = await host.RunAsync();
    var second = await host.RunAsync(from: inside);

    await Assert.That((first.Listed!.BudgetSpent, first.Listed.StoppedAt)).IsEqualTo((true, inside));
    await Assert.That(host.Store.Listed.Keys.Select(_number)).IsEquivalentTo([2, 4])
      .Because("stream 2 was read in two parts, and may have been listed again between them, so its next lap reads it whole");
    await Assert.That((second.Listed!.BudgetSpent, second.Listed.StoppedAt)).IsEqualTo((true, _at(4)))
      .Because("the time was up between two pages of the list, and the next audit starts at the page that was left");
  }

  [Test]
  public async Task AListThatGotNoTurn_JudgesNothing_AndStartsWhereItWouldHaveAsync() {
    var host = new Host { PageTakes = TimeSpan.FromMinutes(6) };
    host.Store.Listed[_stream(1)] = "P";
    host.Pages.Enqueue(new CoverageWalkPage([], null, Refused: true));

    var run = await host.RunAsync();

    await Assert.That((run.Listed!.BudgetSpent, run.Listed.StoppedAt!.StreamId)).IsEqualTo((true, _stream(1)));
    await Assert.That(host.Store.Listed.Count).IsEqualTo(1);
  }

  [Test]
  public async Task APageOfThePassThatGetsNoTurn_IsAskedAgainAsync() {
    var host = new Host();
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    host.Pages.Enqueue(new CoverageWalkPage([], null, Refused: true));
    host.Pages.Enqueue(new CoverageWalkPage([], null));

    var run = await host.RunAsync();

    await Assert.That(host.Asked.Count).IsEqualTo(2);
    await Assert.That(host.Store.Recorded.Count).IsEqualTo(1);
    await Assert.That(run.PassCompletedFrom).IsEqualTo(_now.AddHours(-1));
  }

  [Test]
  public async Task APassThatGetsNoTurnAtAll_IsLeftWhereItWas_AndTheNewEventsAreJudgedAllTheSameAsync() {
    var host = new Host { PageTakes = TimeSpan.FromMinutes(4) };
    host.Store.States.Enqueue(new CoverageVerificationState(40, _pass(estimated: 0)));
    host.Store.Intakes.Enqueue(new CoverageIntake(5, 0, 65, More: false));
    host.Pages.Enqueue(new CoverageWalkPage([], null, Refused: true));

    var run = await host.RunAsync();

    await Assert.That(host.Store.Recorded).IsEmpty();
    await Assert.That((run.PassCompletedFrom, run.PassPairsFound, run.NewEvents)).IsEqualTo((null, 0L, 5L));
  }

  // ---------------------------------------------------------------------------------------------

  private static Guid _stream(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");
  private static int _number(Guid stream) => int.Parse(stream.ToString()[24..], System.Globalization.CultureInfo.InvariantCulture);
  private static readonly IReadOnlyList<CoverageWalkHeldType> _none = [];
  private static CoverageWalkPosition _at(int stream) => new(_stream(stream), null, string.Empty, _none);
  private static PerspectiveCoverageGap _gap(int stream) => new() { StreamId = _stream(stream), PerspectiveName = "P", EventCount = 1 };
  private static CoveragePass _pass(long estimated, long read = 0, int hoursAgo = 1) => new(7, _now.AddHours(-hoursAgo), false, _at(2), read, estimated);

  /// <summary>One audit's collaborators: the scripted store, the scripted pages of the walk, and a clock the pages move.</summary>
  private sealed class Host : NoOpWorkCoordinator, IWorkCoordinator {
    private readonly FakeTimeProvider _clock = new(_now);
    private readonly int _admits;
    private readonly StreamIntegrityOptions _options;

    public Host(int passPages = 1, int admits = int.MaxValue, int streamsPerQuery = 500) {
      Store = new FakeCoverageVerification { PassPages = passPages };
      _admits = admits;
      _options = new StreamIntegrityOptions {
        AuditIntervalMinutes = 60,
        MaxCoverageWalkStreamsPerQuery = streamsPerQuery,
        // With a server that turns the walk away, each statement is a turn of its own, so the next is asked for and refused.
        CoverageWalkQueriesPerTurn = admits == int.MaxValue ? 50 : 1,
        CoverageWalkTurnWait = TimeSpan.FromTicks(1),   // rounds to none: a wait ends without the test waiting
      };
    }

    public FakeCoverageVerification Store { get; }
    public Queue<CoverageWalkPage> Pages { get; } = [];
    public List<CoverageWalkQuery> Asked { get; } = [];
    public TimeSpan PageTakes { get; init; }
    public TimeSpan OpenTakes { get; init; }

    public Task<CoverageWalkPage> ReadCoverageWalkPageAsync(CoverageWalkQuery query, CancellationToken cancellationToken = default) {
      Asked.Add(query);
      _clock.Advance(PageTakes);
      return Task.FromResult(Pages.TryDequeue(out var page) ? page : new CoverageWalkPage([], null));
    }

    public async Task<CoverageVerificationRun> RunAsync(
        int maxGaps = 100, PerspectiveCoverageGap? after = null, CoverageWalkPosition? from = null, bool fullPassNow = false) {
      await using var walk = new PerspectiveCoverageWalk(
        this, CoverageWalkLimits.From(_options), "test", new CountedAdmission(_admits, () => _clock.Advance(OpenTakes)), _clock);
      return await new PerspectiveCoverageVerifier(Store, walk, this, _options, _clock)
        .RunAsync(_settle, maxGaps, after, from, fullPassNow, CancellationToken.None);
    }
  }

  private sealed class CountedAdmission(int admits, Action onAsk) : IHeavyWorkAdmission {
    private int _asked;

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      onAsk();
      return Task.FromResult<IAsyncDisposable?>(++_asked > admits ? null : new Lease());
    }

    private sealed class Lease : IAsyncDisposable {
      public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
  }
}
