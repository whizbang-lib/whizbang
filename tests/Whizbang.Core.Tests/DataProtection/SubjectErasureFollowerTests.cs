// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// One poll of the erasure feed follower (#2980): it drops every new erasure's keys from the instance's cache, then
/// cascades each erasure the service has not cascaded under the service's claim, ringing the other instances first; an
/// unreachable key store or a failed cascade changes nothing it had not finished and leaves the cursor in place.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureFollower.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureFollowerOptions.cs</code-under-test>
public class SubjectErasureFollowerTests {
  private static readonly SubjectErasureFollowerOptions _options = new() { BatchSize = 2 };

  private sealed record Rig(
    FakeSubjectKeyStore Store, SubjectKeyCache Cache, FakeErasureLedger Ledger, FakeErasureCascade Cascade,
    RecordingSignalBus Bus, SubjectErasureFollower Follower);

  private static Rig _rig(bool ledger = true, bool cascade = true, bool bus = true, FakeTimeProvider? clock = null) {
    var store = new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    var fakeLedger = new FakeErasureLedger();
    var fakeCascade = new FakeErasureCascade();
    var signals = new RecordingSignalBus();
    var follower = new SubjectErasureFollower(store, cache, Options.Create(_options), ledger ? fakeLedger : null,
      cascade ? fakeCascade : null, bus ? signals : null, clock ?? new FakeTimeProvider(), null);
    return new Rig(store, cache, fakeLedger, fakeCascade, signals, follower);
  }

  // Creates and caches a key for a new subject, then destroys it in the store as another service would: this instance's
  // cache still holds it.
  private static async Task<SubjectKeyRef> _erasedElsewhereAsync(Rig rig) {
    var key = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData);
    (await rig.Cache.AcquireOrCreateAsync([key])).Dispose();
    await rig.Store.DestroyManyAsync(SubjectKeySelector.ForSubject(key.Subject));
    return key;
  }

  private static async Task<bool> _cachedAsync(Rig rig, SubjectKeyRef key) {
    await using var lease = await rig.Cache.AcquireAsync([key]);
    return lease[key] is not null;
  }

  [Test]
  public async Task ASequenceSeenAboveAnyHeadKnown_WakesTheFollower_AndOneAtOrBelowItDoesNotAsync() {
    // #2852: a key store that reports its feed's head with each answer (the central service) hands it here, so the
    // follower pulls at once rather than at its next poll; a head it already knows, or an older one, wakes nothing.
    var rig = _rig(ledger: false);
    await _erasedElsewhereAsync(rig);

    var beforeAnyPoll = rig.Follower.SequenceSeen(0);
    var above = rig.Follower.SequenceSeen(1);
    var again = rig.Follower.SequenceSeen(1);
    await rig.Follower.PollAsync();
    await _erasedElsewhereAsync(rig);
    var behind = rig.Follower.SequenceSeen(1);
    var ahead = rig.Follower.SequenceSeen(2);

    await Assert.That(beforeAnyPoll).IsFalse().Because("an empty feed's head is no news");
    await Assert.That(above).IsTrue();
    await Assert.That(again).IsFalse().Because("the same head is reported by every answer and wakes once");
    await Assert.That(behind).IsFalse().Because("the poll read head 1");
    await Assert.That(ahead).IsTrue();
  }

  [Test]
  public async Task AHeadAboveTheFeed_NeverAdvancesThePollPastTheFeed_AndDoesNotSilenceTheNextRealHeadAsync() {
    // #3066: a notice can name a sequence the feed does not have yet (or one no feed ever had). It wakes the follower,
    // which pulls the feed as it always does and goes no further than the feed; and once the poll has read the real
    // head, the next head above it wakes the follower again.
    var rig = _rig();
    var first = await _erasedElsewhereAsync(rig);

    var woke = rig.Follower.SequenceSeen(50);
    var progress = await rig.Follower.PollAsync();
    var second = await _erasedElsewhereAsync(rig);
    var nextRealHead = rig.Follower.SequenceSeen(2);
    var after = await rig.Follower.PollAsync();

    await Assert.That(woke).IsTrue();
    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1)).Because("the feed's head is 1, whatever was announced");
    await Assert.That(rig.Cascade.Cascaded.Select(e => e.Sequence)).IsEquivalentTo([1L, 2L]);
    await Assert.That(nextRealHead).IsTrue().Because("the poll read head 1, so head 2 is news");
    await Assert.That(after).IsEqualTo(new SubjectErasureFollowerProgress(2, 2, 2));
    await Assert.That(await _cachedAsync(rig, first)).IsFalse();
    await Assert.That(await _cachedAsync(rig, second)).IsFalse();
  }

  [Test]
  public async Task APoll_DropsEveryNewErasuresKeysFromTheCache_PageByPageAsync() {
    var rig = _rig(ledger: false);
    var keys = new List<SubjectKeyRef>();
    for (var i = 0; i < 3; i++) {
      keys.Add(await _erasedElsewhereAsync(rig));
    }
    var survivor = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Financial);
    (await rig.Cache.AcquireOrCreateAsync([survivor])).Dispose();

    var progress = await rig.Follower.PollAsync();

    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(3, 3, null));
    await Assert.That(rig.Follower.EvictedThrough).IsEqualTo(3L);
    await Assert.That(rig.Cache.Count).IsEqualTo(1).Because("only the survivor stays cached");
    foreach (var key in keys) {
      await Assert.That(await _cachedAsync(rig, key)).IsFalse();
    }
  }

  [Test]
  public async Task TheFirstPoll_EvictsFromTheServicesCursor_AndLaterPollsFromWhereTheyStoppedAsync() {
    var rig = _rig(cascade: false);
    await _erasedElsewhereAsync(rig);
    await _erasedElsewhereAsync(rig);
    rig.Ledger.Cursor = 1;
    var reads = rig.Store.FeedReads;

    var first = await rig.Follower.PollAsync();
    var readsOfFirst = rig.Store.FeedReads - reads;
    var second = await rig.Follower.PollAsync();

    await Assert.That(first).IsEqualTo(new SubjectErasureFollowerProgress(2, 2, 1));
    await Assert.That(readsOfFirst).IsEqualTo(2).Because("the head, then one page from the cursor");
    await Assert.That(second).IsEqualTo(new SubjectErasureFollowerProgress(2, 2, 1));
    await Assert.That(rig.Ledger.Tombstones).IsEmpty().Because("without a cascade the follower only evicts");
  }

  [Test]
  public async Task APoll_CascadesEachErasureOnce_AfterEvicting_RingingTheOtherInstancesFirstAsync() {
    var rig = _rig();
    var first = await _erasedElsewhereAsync(rig);
    var second = await _erasedElsewhereAsync(rig);
    var cachedWhenCascaded = new List<bool>();
    var ringsWhenCascaded = new List<int>();
    rig.Cascade.OnCascade = erasure => {
      cachedWhenCascaded.Add(rig.Cache.Count > 0);
      ringsWhenCascaded.Add(rig.Bus.Published.Count);
    };

    var progress = await rig.Follower.PollAsync();
    var again = await rig.Follower.PollAsync();

    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(2, 2, 2));
    await Assert.That(again.Cursor).IsEqualTo(2L);
    await Assert.That(rig.Cascade.Cascaded.Select(e => e.Sequence)).IsEquivalentTo([1L, 2L]);
    await Assert.That(rig.Ledger.Tombstones.Select(t => t.Outcome.StreamsLocated)).IsEquivalentTo([1, 1]);
    await Assert.That(rig.Cascade.Cascaded[0].Removed).IsEquivalentTo([first]);
    await Assert.That(rig.Cascade.Cascaded[1].Removed).IsEquivalentTo([second]);
    await Assert.That(cachedWhenCascaded).IsEquivalentTo([false, false]).Because("the keys are dropped before any cascade");
    await Assert.That(ringsWhenCascaded).IsEquivalentTo([1, 2]).Because("each cascade rings the other instances first");
    await Assert.That(rig.Bus.Published.Cast<SubjectErasedSignal>()).IsEquivalentTo([new SubjectErasedSignal("1"), new SubjectErasedSignal("2")]);
    await Assert.That(rig.Ledger.ClaimsReleased).IsEqualTo(4).Because("each claim is released, the idle ones included");
  }

  [Test]
  public async Task WhileAnotherInstanceHoldsTheClaim_APollEvicts_ButCascadesNothingAsync() {
    var rig = _rig();
    var key = await _erasedElsewhereAsync(rig);
    rig.Ledger.HeldElsewhere = true;

    var progress = await rig.Follower.PollAsync();

    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 0));
    await Assert.That(await _cachedAsync(rig, key)).IsFalse();
    await Assert.That(rig.Cascade.Cascaded).IsEmpty();
  }

  [Test]
  public async Task AFailedCascade_LeavesTheCursor_AndTheNextPollCascadesAgainAsync() {
    var rig = _rig();
    await _erasedElsewhereAsync(rig);
    rig.Cascade.Failure = new InvalidOperationException("a perspective failed to rebuild");

    await Assert.That(async () => await rig.Follower.PollAsync()).Throws<InvalidOperationException>();
    var cursorAfterFailure = rig.Ledger.Cursor;
    rig.Cascade.Failure = null;
    var progress = await rig.Follower.PollAsync();

    await Assert.That(cursorAfterFailure).IsEqualTo(0L);
    await Assert.That(progress.Cursor).IsEqualTo(1L);
    await Assert.That(rig.Ledger.Tombstones).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AStalledCascade_IsAFault_ReportedDegraded_NamingTheErasure_UntilItSucceedsAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    var rig = _rig(clock: clock);
    await _erasedElsewhereAsync(rig);
    rig.Cascade.Failure = new SubjectErasureCascadeException("a perspective cannot fold a redacted value");
    var health = new SubjectErasureHealthSource(rig.Follower);
    var healthy = await health.ReportAsync(CancellationToken.None);

    await Assert.That(async () => await rig.Follower.PollAsync()).Throws<SubjectErasureCascadeException>();
    clock.Advance(TimeSpan.FromMinutes(5));
    await Assert.That(async () => await rig.Follower.PollAsync()).Throws<SubjectErasureCascadeException>();
    var fault = rig.Follower.Fault;
    var stalled = await health.ReportAsync(CancellationToken.None);
    rig.Cascade.Failure = null;
    await rig.Follower.PollAsync();
    var recovered = await health.ReportAsync(CancellationToken.None);

    await Assert.That(health.Component).IsEqualTo("subject-erasure");
    await Assert.That(healthy.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Operational);
    await Assert.That(fault).IsEqualTo(new SubjectErasureFollowerFault(1, "a perspective cannot fold a redacted value", clock.GetUtcNow().AddMinutes(-5)))
      .Because("the fault is dated from the first failure, not the latest");
    await Assert.That(stalled.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Degraded);
    await Assert.That(stalled.Detail!).Contains("erasure 1").And.Contains("a perspective cannot fold a redacted value");
    await Assert.That(rig.Follower.Fault).IsNull();
    await Assert.That(recovered.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Operational);
  }

  [Test]
  public async Task AnUnreachableKeyStore_IsAFault_WithNoErasureNamed_ReportedDegradedAsync() {
    var rig = _rig();
    rig.Store.FeedFailure = new TimeoutException("the key store did not answer");

    await Assert.That(async () => await rig.Follower.PollAsync()).Throws<TimeoutException>();
    var report = await new SubjectErasureHealthSource(rig.Follower).ReportAsync(CancellationToken.None);

    await Assert.That(rig.Follower.Fault!.StalledAt).IsNull();
    await Assert.That(report.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Degraded);
    await Assert.That(report.Detail!).Contains("the key store did not answer");
    await Assert.That(() => new SubjectErasureHealthSource(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AnUnreachableKeyStore_EvictsAndCascadesNothing_AndTheNextPollCatchesUpAsync() {
    var rig = _rig();
    var key = await _erasedElsewhereAsync(rig);
    rig.Store.FeedFailure = new TimeoutException("the key store did not answer");

    await Assert.That(async () => await rig.Follower.PollAsync()).Throws<TimeoutException>();
    var evictedWhileUnreachable = rig.Follower.EvictedThrough;
    rig.Store.FeedFailure = null;
    var progress = await rig.Follower.PollAsync();

    await Assert.That(evictedWhileUnreachable).IsEqualTo(-1L);
    await Assert.That(rig.Cascade.Cascaded).Count().IsEqualTo(1);
    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1));
    await Assert.That(await _cachedAsync(rig, key)).IsFalse();
  }

  [Test]
  public async Task APollWithNoBus_StillCascades_AndRaisesPolledAsync() {
    var rig = _rig(bus: false);
    await _erasedElsewhereAsync(rig);
    SubjectErasureFollowerProgress? heard = null;
    rig.Follower.Polled += progress => heard = progress;

    await rig.Follower.PollAsync();

    await Assert.That(heard).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1));
    await Assert.That(rig.Bus.Published).IsEmpty();
  }

  [Test]
  public async Task AFeedThatEndsShortOfItsHead_StopsTheEvictionAndTheCascadeThereAsync() {
    var rig = _rig();
    var short_ = new ShortFeedStore(rig.Store);
    var follower = new SubjectErasureFollower(short_, rig.Cache, Options.Create(_options), rig.Ledger, rig.Cascade, null,
      new FakeTimeProvider(), null);

    var progress = await follower.PollAsync();

    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(5, 0, 0));
    await Assert.That(rig.Cascade.Cascaded).IsEmpty();
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    var rig = _rig();
    var options = Options.Create(_options);

    await Assert.That(() => new SubjectErasureFollower(null!, rig.Cache, options, null, null, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectErasureFollower(rig.Store, null!, options, null, null, null, null, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectErasureFollower(rig.Store, rig.Cache, null!, null, null, null, null, null)).Throws<ArgumentNullException>();
    using var defaults = new SubjectErasureFollower(rig.Store, rig.Cache, options, null, null, null, null, null);
    await Assert.That((await defaults.PollAsync()).Cursor).IsNull();
  }

  [Test]
  public async Task TheOptions_AreReadFromConfiguration_OrDefault_AndABadValueIsRefusedAsync() {
    static IConfiguration config(params (string Key, string Value)[] pairs) =>
      new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    var defaults = SubjectErasureFollowerOptions.Read(null);
    var set = SubjectErasureFollowerOptions.Read(config(
      ("Whizbang:DataProtection:Erasure:PollInterval", "00:00:05"), ("Whizbang:DataProtection:Erasure:BatchSize", "7")));

    await Assert.That(defaults.PollInterval).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(defaults.BatchSize).IsEqualTo(100);
    await Assert.That(set.PollInterval).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(set.BatchSize).IsEqualTo(7);
    await Assert.That(() => SubjectErasureFollowerOptions.Read(config(("Whizbang:DataProtection:Erasure:PollInterval", "soon"))))
      .Throws<InvalidOperationException>().WithMessageContaining("PollInterval");
    await Assert.That(() => SubjectErasureFollowerOptions.Read(config(("Whizbang:DataProtection:Erasure:PollInterval", "-00:00:01"))))
      .Throws<InvalidOperationException>();
    await Assert.That(() => SubjectErasureFollowerOptions.Read(config(("Whizbang:DataProtection:Erasure:BatchSize", "0"))))
      .Throws<InvalidOperationException>().WithMessageContaining("BatchSize");
    await Assert.That(() => SubjectErasureFollowerOptions.Read(config(("Whizbang:DataProtection:Erasure:BatchSize", "many"))))
      .Throws<InvalidOperationException>();
  }

  /// <summary>A store whose feed reports a head of 5 but holds no entries: a feed read lagging its head.</summary>
  private sealed class ShortFeedStore(FakeSubjectKeyStore inner) : ISubjectKeyStore {
    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(5L);

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<SubjectErasure>>([]);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      inner.GetOrCreateManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      inner.GetManyAsync(refs, cancellationToken);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      inner.GetManyAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      inner.DescribeAsync(selector, cancellationToken);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.DestroyManyAsync(selector, dryRun, cancellationToken);
  }
}
