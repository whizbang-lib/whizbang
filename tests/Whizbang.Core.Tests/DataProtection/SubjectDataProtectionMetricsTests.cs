// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Tests.Observability;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Subject data protection's meters (#3009), each asserted by driving the behavior it counts: an erasure through the
/// eraser (requests by level and origin, keys destroyed), a cascade through the follower (streams rebuilt, rows redacted
/// and purged, snapshots redacted, hashes cleared, the lag behind the feed and a stalled cascade), the key cache (hits and
/// misses) and a synchronous key fetch that had to wait.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectDataProtectionMetrics.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/MeteredSubjectErasureCascade.cs</code-under-test>
public class SubjectDataProtectionMetricsTests {
  private static readonly Guid _alice = Guid.CreateVersion7();
  private static readonly Guid _bob = Guid.CreateVersion7();
  private static readonly SubjectKeyRef _aliceDefault = new(_alice, DataClass.PersonalData);
  private static readonly SubjectKeyRef _aliceMarketing = new(_alice, DataClass.PersonalData, "Marketing");
  private static readonly SubjectKeyRef _aliceFinancial = new(_alice, DataClass.Financial);
  private static readonly SubjectKeyRef _bobDefault = new(_bob, DataClass.PersonalData);
  private static readonly DateTimeOffset _start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  private static async Task<FakeSubjectKeyStore> _storeAsync() {
    var store = new FakeSubjectKeyStore();
    await store.GetOrCreateManyAsync([_aliceDefault, _aliceMarketing, _aliceFinancial, _bobDefault]);
    return store;
  }

  private static double _value(MetricAssertionHelper helper, string instrument, params (string Tag, string Value)[] tags) =>
    helper.GetByName(instrument).Single(m => tags.All(t => m.Tags.GetValueOrDefault(t.Tag) == t.Value)).Value;

  [Test]
  public async Task EveryErasureSeries_ExistsAtZero_BeforeAnythingIsErasedAsync() {
    using var factory = new TestMeterFactory();
    _ = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    var requests = helper.GetByName(SubjectDataProtectionMetrics.ERASURE_REQUESTS);
    var keys = helper.GetByName(SubjectDataProtectionMetrics.KEYS_DESTROYED);

    await Assert.That(factory.CreatedMeterNames).IsEquivalentTo([SubjectDataProtectionMetrics.METER_NAME]);
    await Assert.That(requests.Count).IsEqualTo(12).Because("four levels by three origins");
    await Assert.That(requests.All(m => m.Value == 0)).IsTrue();
    await Assert.That(requests.Select(m => m.Tags[SubjectDataProtectionMetrics.LEVEL_TAG]).Distinct())
      .IsEquivalentTo(["subject", "class", "purpose", "selector"]);
    await Assert.That(keys.Select(m => m.Tags[SubjectDataProtectionMetrics.ORIGIN_TAG]))
      .IsEquivalentTo(["on_demand", "scheduled", "retention"]);
    await Assert.That(() => new SubjectDataProtectionMetrics(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AnErasure_CountsOneRequestAtItsLevelAndOrigin_AndTheKeysItDestroyedAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var eraser = new SubjectEraser(await _storeAsync(), locator: null, signals: null, metrics);

    await eraser.EraseSubjectPurposeAsync(_alice, DataClass.PersonalData, "Marketing");
    await eraser.EraseSubjectClassAsync(_alice, DataClass.Financial);
    await eraser.EraseSubjectAsync(_alice);
    await eraser.EraseManyAsync(new SubjectKeySelector { Classes = [DataClass.PersonalData], Origin = SubjectErasureOrigin.Retention });
    await eraser.EraseManyAsync(SubjectKeySelector.ForSubject(_bob) with { Origin = SubjectErasureOrigin.Scheduled });

    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "purpose"), ("origin", "on_demand"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "class"), ("origin", "on_demand"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "subject"), ("origin", "on_demand"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "selector"), ("origin", "retention"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "subject"), ("origin", "scheduled"))).IsEqualTo(1)
      .Because("the scheduled erasure of bob found his key already gone, and is still a request");
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "on_demand"))).IsEqualTo(3);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "retention"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "scheduled"))).IsEqualTo(0);
    await Assert.That(metrics.ErasureRequests(SubjectErasureLevel.Subject, SubjectErasureOrigin.OnDemand)).IsEqualTo(1);
    await Assert.That(metrics.KeysDestroyed(SubjectErasureOrigin.OnDemand)).IsEqualTo(3);
  }

  [Test]
  public async Task ADryRun_CountsNothingAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    var eraser = new SubjectEraser(await _storeAsync(), locator: null, signals: null, metrics);

    await eraser.EraseSubjectAsync(_alice, dryRun: true);

    await Assert.That(metrics.ErasureRequests(SubjectErasureLevel.Subject, SubjectErasureOrigin.OnDemand)).IsEqualTo(0);
    await Assert.That(metrics.KeysDestroyed(SubjectErasureOrigin.OnDemand)).IsEqualTo(0);
  }

  [Test]
  public async Task ACascade_CountsWhatItCleared_AndAFailedOneIsStalledUntilItSucceedsAsync() {
    using var factory = new TestMeterFactory();
    var time = new FakeTimeProvider(_start);
    var metrics = new SubjectDataProtectionMetrics(factory, time);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var inner = new OutcomeCascade(new SubjectErasureOutcome(
      StreamsLocated: 9, StreamsRebuilt: 2, RowsPurged: 3, RowsRedacted: 4, HashesCleared: 5, SnapshotsRedacted: 6));
    var cascade = new MeteredSubjectErasureCascade(inner, metrics);
    var erasure = new SubjectErasure(1, SubjectKeySelector.ForSubject(_alice), [_aliceDefault], _start);

    var idle = _value(helper, SubjectDataProtectionMetrics.CASCADE_STALLED);
    inner.Failure = new InvalidOperationException("a perspective cannot fold a redacted value");
    await Assert.That(async () => await cascade.CascadeAsync(erasure)).Throws<InvalidOperationException>();
    time.Advance(TimeSpan.FromSeconds(90));
    var stalled = _value(helper, SubjectDataProtectionMetrics.CASCADE_STALLED);
    var stalledAge = _value(helper, SubjectDataProtectionMetrics.CASCADE_LAG_AGE);
    var rebuiltWhileStalled = _value(helper, SubjectDataProtectionMetrics.STREAMS_REBUILT);
    inner.Failure = null;
    var outcome = await cascade.CascadeAsync(erasure);

    await Assert.That(idle).IsEqualTo(0);
    await Assert.That(stalled).IsEqualTo(1);
    await Assert.That(stalledAge).IsEqualTo(90).Because("the erasure was committed 90 seconds before the reading");
    await Assert.That(rebuiltWhileStalled).IsEqualTo(0).Because("a failed cascade is counted when it succeeds");
    await Assert.That(outcome.StreamsRebuilt).IsEqualTo(2);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.STREAMS_REBUILT)).IsEqualTo(2);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ROWS_PURGED)).IsEqualTo(3);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ROWS_REDACTED)).IsEqualTo(4);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.HASHES_CLEARED)).IsEqualTo(5);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.SNAPSHOTS_REDACTED)).IsEqualTo(6);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.CASCADE_STALLED)).IsEqualTo(0);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.CASCADE_LAG_AGE)).IsEqualTo(0);
  }

  [Test]
  public async Task ACanceledCascade_IsNotAStalledOneAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var inner = new OutcomeCascade(SubjectErasureOutcome.None) { Failure = new OperationCanceledException() };
    var erasure = new SubjectErasure(1, SubjectKeySelector.ForSubject(_alice), [_aliceDefault], _start);

    await Assert.That(async () => await new MeteredSubjectErasureCascade(inner, metrics).CascadeAsync(erasure))
      .Throws<OperationCanceledException>();

    await Assert.That(_value(helper, SubjectDataProtectionMetrics.CASCADE_STALLED)).IsEqualTo(0)
      .Because("an instance that is stopping has not stalled");
  }

  [Test]
  public async Task TheFollowersPoll_ReportsHowFarTheServiceIsBehindTheFeedAsync() {
    var backing = await _storeAsync();
    var ledger = new FakeErasureLedger { HeldElsewhere = true };
    var services = new ServiceCollection();
    services.AddSingleton<ISubjectErasureLedger>(ledger);
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var metrics = provider.GetRequiredService<SubjectDataProtectionMetrics>();
    var follower = provider.GetRequiredService<SubjectErasureFollower>();
    await backing.DestroyManyAsync(SubjectKeySelector.ForSubject(_alice));
    await backing.DestroyManyAsync(SubjectKeySelector.ForSubject(_bob));

    await follower.PollAsync();
    var behind = metrics.CascadeLag;
    ledger.Cursor = 2;
    await follower.PollAsync();

    await Assert.That(behind).IsEqualTo(2).Because("another instance holds the claim and has cascaded neither erasure yet");
    await Assert.That(metrics.CascadeLag).IsEqualTo(0);
  }

  [Test]
  public async Task TheLagGauge_ReportsTheLastPollsDistance_AndAServiceWithNoLedgerIsMeasuredByItsEvictionsAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);

    var before = _value(helper, SubjectDataProtectionMetrics.CASCADE_LAG);
    metrics.RecordPoll(new SubjectErasureFollowerProgress(Head: 7, EvictedThrough: 7, Cursor: 4));
    var withLedger = _value(helper, SubjectDataProtectionMetrics.CASCADE_LAG);
    metrics.RecordPoll(new SubjectErasureFollowerProgress(Head: 7, EvictedThrough: 6, Cursor: null));

    await Assert.That(before).IsEqualTo(0);
    await Assert.That(withLedger).IsEqualTo(3);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.CASCADE_LAG)).IsEqualTo(1);
    await Assert.That(() => metrics.RecordPoll(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheRegisteredFollower_CountsItsCascades_ThroughTheServicesMetricsAsync() {
    var backing = await _storeAsync();
    var inner = new OutcomeCascade(new SubjectErasureOutcome(1, 1, 0, 0, 0, 0));
    var services = new ServiceCollection();
    services.AddSingleton<ISubjectErasureLedger>(new FakeErasureLedger());
    services.AddSingleton<ISubjectStreamLocator>(new FakeStreamLocator([]));
    services.AddSingleton<ISubjectErasureRows>(new NoRows());
    services.AddSingleton<ISubjectErasureCascade>(inner);
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    using var helper = new MetricAssertionHelper(_meterOf(provider));

    await provider.GetRequiredService<ISubjectEraser>().EraseSubjectAsync(_alice);
    await provider.GetRequiredService<SubjectErasureFollower>().PollAsync();

    await Assert.That(_value(helper, SubjectDataProtectionMetrics.STREAMS_REBUILT)).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.ERASURE_REQUESTS, ("level", "subject"), ("origin", "on_demand"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEYS_DESTROYED, ("origin", "on_demand"))).IsEqualTo(3);
  }

  [Test]
  public async Task TheKeyCache_CountsAHitForAResidentKey_AndAMissForOneItFetchesAsync() {
    var backing = await _storeAsync();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    using var helper = new MetricAssertionHelper(_meterOf(provider));
    var cache = provider.GetRequiredService<ISubjectKeyCache>();

    (await cache.AcquireAsync([_aliceDefault, _aliceMarketing])).Dispose();
    (await cache.AcquireAsync([_aliceDefault, _bobDefault])).Dispose();

    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEY_CACHE_MISSES)).IsEqualTo(3);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEY_CACHE_HITS)).IsEqualTo(1);
  }

  [Test]
  public async Task TheKeyFetchWaits_ReportTheLeasesBlockingFetchesAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    long waits = 0;

    var unobserved = _value(helper, SubjectDataProtectionMetrics.KEY_FETCH_WAITS);
    metrics.ObserveKeyFetchWaits(() => waits);
    waits = 4;

    await Assert.That(unobserved).IsEqualTo(0);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEY_FETCH_WAITS)).IsEqualTo(4);
  }

  [Test]
  public async Task TheRegisteredLeases_AreTheOnesTheKeyFetchWaitsReadAsync() {
    var backing = await _storeAsync();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    using var helper = new MetricAssertionHelper(_meterOf(provider));

    var leases = provider.GetRequiredService<ProtectedPayloadLeases>();

    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEY_FETCH_WAITS)).IsEqualTo(leases.BlockingFetches);
    await Assert.That(provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.KeyFetchTimeout).IsEqualTo(leases.KeyFetchTimeout);
  }

  [Test]
  public async Task ACountOrAReading_WithNothingToRead_IsRefusedAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    var cascade = new MeteredSubjectErasureCascade(new OutcomeCascade(SubjectErasureOutcome.None), metrics);

    await Assert.That(() => metrics.CountCascade(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => metrics.ObserveKeyCache(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => metrics.ObserveKeyFetchWaits(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await cascade.CascadeAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ErasureNotices_PublishedFailedAndReceived_ExistAtZero_AndCountAsync() {
    // #3066: the broker push for erasures, counted where it is published (the central service) and received (every service).
    using var factory = new TestMeterFactory();
    var metrics = new SubjectDataProtectionMetrics(factory);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var atZero = (
      _value(helper, SubjectDataProtectionMetrics.NOTICES_PUBLISHED),
      _value(helper, SubjectDataProtectionMetrics.NOTICE_PUBLISH_FAILURES),
      _value(helper, SubjectDataProtectionMetrics.NOTICES_RECEIVED));

    metrics.CountNoticePublished();
    metrics.CountNoticePublished();
    metrics.CountNoticePublishFailed();
    metrics.CountNoticeReceived();
    metrics.CountNoticeReceived();
    metrics.CountNoticeReceived();
    using var after = new MetricAssertionHelper(factory.CreatedMeters[0]);

    await Assert.That(atZero).IsEqualTo((0d, 0d, 0d));
    await Assert.That(_value(after, SubjectDataProtectionMetrics.NOTICES_PUBLISHED)).IsEqualTo(2);
    await Assert.That(_value(after, SubjectDataProtectionMetrics.NOTICE_PUBLISH_FAILURES)).IsEqualTo(1);
    await Assert.That(_value(after, SubjectDataProtectionMetrics.NOTICES_RECEIVED)).IsEqualTo(3);
    await Assert.That((metrics.NoticesPublished, metrics.NoticePublishFailures, metrics.NoticesReceived)).IsEqualTo((2L, 1L, 3L));
  }

  // The meter the provider's own factory created for subject data protection: other tests' meters are never read.
  private static System.Diagnostics.Metrics.Meter _meterOf(ServiceProvider provider) =>
    provider.GetRequiredService<SubjectDataProtectionMetrics>().Meter;

  private sealed class OutcomeCascade(SubjectErasureOutcome outcome) : ISubjectErasureCascade {
    public Exception? Failure { get; set; }

    public ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) =>
      Failure is { } failure ? ValueTask.FromException<SubjectErasureOutcome>(failure) : ValueTask.FromResult(outcome);
  }

  private sealed class NoRows : ISubjectErasureRows {
    public ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid>? subjects, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<Guid>>([]);

    public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) => ValueTask.FromResult(0);

    public ValueTask<int> ClearIndexHashesAsync(string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);

    public ValueTask<int> RedactRowsAsync(string table, IReadOnlyCollection<Guid> rows, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);

    public ValueTask<int> RedactSnapshotsAsync(string perspectiveName, IReadOnlyCollection<Guid> streams, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);
  }

  /// <summary>
  /// #3089: keys re-wrapped, data-key versions made and documents re-encrypted (by kind) are counted, and the age of the
  /// oldest key encryption key wrap in use is read on the clock, zero until measured or when nothing is held.
  /// </summary>
  [Test]
  public async Task Rotation_IsCounted_AndTheOldestWrapsAge_IsReadOnTheClockAsync() {
    using var factory = new TestMeterFactory();
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    var metrics = new SubjectDataProtectionMetrics(factory, clock);
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var unmeasured = _value(helper, SubjectDataProtectionMetrics.KEK_OLDEST_AGE);

    metrics.CountRewrapped(3);
    metrics.CountVersionsCreated(2);
    metrics.CountReencrypted(SealedDocumentKind.Row, 4);
    metrics.CountReencrypted(SealedDocumentKind.Event, 1);
    metrics.RecordOldestWrap(clock.GetUtcNow() - TimeSpan.FromDays(10));
    var measured = _value(helper, SubjectDataProtectionMetrics.KEK_OLDEST_AGE);
    metrics.RecordOldestWrap(null);

    await Assert.That(unmeasured).IsEqualTo(0);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEYS_REWRAPPED)).IsEqualTo(3);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEY_VERSIONS_CREATED)).IsEqualTo(2);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.DOCUMENTS_REENCRYPTED, ("kind", "row"))).IsEqualTo(4);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.DOCUMENTS_REENCRYPTED, ("kind", "event"))).IsEqualTo(1);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.DOCUMENTS_REENCRYPTED, ("kind", "snapshot"))).IsEqualTo(0);
    await Assert.That(measured).IsEqualTo(TimeSpan.FromDays(10).TotalSeconds);
    await Assert.That(_value(helper, SubjectDataProtectionMetrics.KEK_OLDEST_AGE)).IsEqualTo(0).Because("nothing is held");
    await Assert.That(metrics.OldestWrapAt).IsNull();
  }
}
