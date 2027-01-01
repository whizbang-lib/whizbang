// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Locks;
using Whizbang.Core.Tests.Locks;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Retention (#3009): a policy per (data class, purpose) erases the keys created longer ago than its period, as bulk
/// selector erasures in bounded batches recorded as retention's; a dry run reports exactly what the sweep then erases; a
/// sweep never uses a selector that leaves the class, the purpose or the subjects open; one instance sweeps at a time.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectRetentionSweeper.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectRetentionOptions.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
public class SubjectRetentionSweeperTests {
  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _thirtyDays = TimeSpan.FromDays(30);
  private static readonly SubjectRetentionPolicy _personal = new(DataClass.PersonalData, null, _thirtyDays);
  private static readonly SubjectRetentionPolicy _marketing = new(DataClass.PersonalData, "Marketing", TimeSpan.FromDays(10));

  private sealed class Harness {
    public Harness(params SubjectRetentionPolicy[] policies) : this(500, policies) {
    }

    public Harness(int batchSize, params SubjectRetentionPolicy[] policies) {
      Kit.Time.SetUtcNow(_start);
      Store.Now = _start;
      Eraser = new HookEraser(new SubjectEraser(Store, null, null));
      var options = new SubjectRetentionOptions { BatchSize = batchSize };
      foreach (var policy in policies) {
        options.Policies.Add(policy);
      }
      Sweeper = new SubjectRetentionSweeper(Store, Eraser, Kit.Locks, Options.Create(options), Kit.Time, logger: null);
    }

    public LockTestKit Kit { get; } = new();
    public FakeSubjectKeyStore Store { get; } = new();
    public HookEraser Eraser { get; }
    public SubjectRetentionSweeper Sweeper { get; }

    /// <summary>Creates a key for a new subject now, then lets <paramref name="age"/> pass.</summary>
    public async Task<SubjectKeyRef> KeyAsync(string dataClass, string? purpose, TimeSpan age) {
      var key = new SubjectKeyRef(Guid.CreateVersion7(), dataClass, purpose);
      await Store.GetOrCreateManyAsync([key]);
      Advance(age);
      return key;
    }

    public void Advance(TimeSpan by) {
      Kit.Time.Advance(by);
      Store.Now = Kit.Time.GetUtcNow();
    }
  }

  [Test]
  public async Task ADryRun_ChangesNothing_AndReportsExactlyWhatTheSweepThenErasesAsync() {
    var harness = new Harness(_personal, _marketing);
    var financial = await harness.KeyAsync(DataClass.Financial, null, TimeSpan.FromDays(400));
    var oldPersonal = await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.FromDays(25));
    var oldMarketing = await harness.KeyAsync(DataClass.PersonalData, "Marketing", TimeSpan.FromDays(11));
    var youngPersonal = await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.FromDays(1));

    var preview = await harness.Sweeper.SweepAsync(dryRun: true);
    var heldAfterPreview = harness.Store.Held.Count;
    var destroysAfterPreview = harness.Store.Destroyed.Count;
    var effect = await harness.Sweeper.SweepAsync();

    await Assert.That(preview.DryRun).IsTrue();
    await Assert.That(effect.DryRun).IsFalse();
    await Assert.That(heldAfterPreview).IsEqualTo(4);
    await Assert.That(destroysAfterPreview).IsEqualTo(0).Because("a dry run asks what is held and destroys nothing");
    await Assert.That(preview.AllKeys()).IsEquivalentTo([oldPersonal, oldMarketing]);
    await Assert.That(effect.AllKeys()).IsEquivalentTo(preview.AllKeys()).Because("the dry run equals the effect");
    await Assert.That(effect.Policies.Select(p => p.Policy)).IsEquivalentTo([_personal, _marketing]);
    await Assert.That(effect.Policies.Single(p => p.Policy == _personal).CreatedBefore).IsEqualTo(harness.Kit.Time.GetUtcNow() - _thirtyDays);
    await Assert.That(effect.Policies.Single(p => p.Policy == _personal).Erasures).IsEqualTo(1);
    await Assert.That(preview.Policies.Sum(p => p.Erasures)).IsEqualTo(0);
    await Assert.That(harness.Store.Held).IsEquivalentTo([youngPersonal, financial])
      .Because("a class with no policy is kept however old, and a key younger than the period stays");
    await Assert.That(effect.HeldElsewhere || effect.LockLost).IsFalse();
  }

  [Test]
  public async Task ASweep_ErasesInBoundedBatches_AndNoSelectorOfItLeavesAnAxisOpenAsync() {
    var harness = new Harness(batchSize: 2, _personal);
    var keys = new List<SubjectKeyRef>();
    for (var i = 0; i < 5; i++) {
      keys.Add(await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.Zero));
    }
    harness.Advance(TimeSpan.FromDays(31));
    var cutoff = harness.Kit.Time.GetUtcNow() - _thirtyDays;

    var effect = await harness.Sweeper.SweepAsync();

    var destroys = harness.Store.Destroyed.ConvertAll(d => d.Selector);
    await Assert.That(effect.AllKeys()).IsEquivalentTo(keys);
    await Assert.That(effect.Policies.Single().Erasures).IsEqualTo(3);
    await Assert.That(destroys.Select(s => s.Subjects!.Count)).IsEquivalentTo([2, 2, 1]);
    await Assert.That(destroys.SelectMany(s => s.Subjects!)).IsEquivalentTo(keys.Select(k => k.Subject));
    foreach (var selector in destroys.Concat(harness.Store.Described)) {
      await Assert.That(selector.Classes).IsEquivalentTo([DataClass.PersonalData]);
      await Assert.That(selector.Purposes).IsEquivalentTo(new string?[] { null });
      await Assert.That(selector.CreatedBefore).IsEqualTo(cutoff);
      await Assert.That(selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
      await Assert.That(selector.IsOpen).IsFalse();
    }
    await Assert.That(destroys.All(s => s.Level == SubjectErasureLevel.Selector)).IsTrue();
  }

  [Test]
  public async Task AKeysAge_RunsFromItsCreation_SoDataWrittenAfterAnErasureStartsANewPeriodAsync() {
    var harness = new Harness(_personal);
    var subject = Guid.CreateVersion7();
    var key = new SubjectKeyRef(subject, DataClass.PersonalData);
    await harness.Store.GetOrCreateManyAsync([key]);

    harness.Advance(_thirtyDays);
    var atThePeriod = await harness.Sweeper.SweepAsync();
    harness.Advance(TimeSpan.FromSeconds(1));
    var pastThePeriod = await harness.Sweeper.SweepAsync();
    await harness.Store.GetOrCreateManyAsync([key]);
    harness.Advance(TimeSpan.FromDays(29));
    var afterANewWrite = await harness.Sweeper.SweepAsync();

    await Assert.That(atThePeriod.AllKeys()).IsEmpty().Because("a key is erased once it is older than the period, not when it reaches it");
    await Assert.That(pastThePeriod.AllKeys()).IsEquivalentTo([key]);
    await Assert.That(afterANewWrite.AllKeys()).IsEmpty().Because("a write after the erasure made a new key, whose age starts then");
    await Assert.That(harness.Store.Held).IsEquivalentTo([key]);
  }

  [Test]
  public async Task APolicy_ErasesItsOwnPurposeOnly_AndNoPurposeMeansTheClassesDefaultKeyAsync() {
    var harness = new Harness(_marketing);
    var subject = Guid.CreateVersion7();
    var defaultKey = new SubjectKeyRef(subject, DataClass.PersonalData);
    var marketingKey = new SubjectKeyRef(subject, DataClass.PersonalData, "Marketing");
    await harness.Store.GetOrCreateManyAsync([defaultKey, marketingKey]);
    harness.Advance(TimeSpan.FromDays(20));

    var marketingSweep = await harness.Sweeper.SweepAsync();
    var defaultHarness = new Harness(_personal);
    await defaultHarness.Store.GetOrCreateManyAsync([defaultKey, marketingKey]);
    defaultHarness.Advance(TimeSpan.FromDays(40));
    var defaultSweep = await defaultHarness.Sweeper.SweepAsync();

    await Assert.That(marketingSweep.AllKeys()).IsEquivalentTo([marketingKey]);
    await Assert.That(defaultSweep.AllKeys()).IsEquivalentTo([defaultKey]);
  }

  [Test]
  public async Task WhileAnotherInstanceSweeps_ThisOneErasesNothing_AndADryRunStillAnswersAsync() {
    var harness = new Harness(_personal);
    var key = await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.FromDays(31));
    await using (await harness.Kit.Locks.AcquireSessionAsync<SubjectRetentionSweepLock>(SubjectRetentionSweepLock.KEY)) {
      var refused = await harness.Sweeper.SweepAsync();
      var preview = await harness.Sweeper.SweepAsync(dryRun: true);

      await Assert.That(refused.HeldElsewhere).IsTrue();
      await Assert.That(refused.AllKeys()).IsEmpty();
      await Assert.That(refused.Policies).IsEmpty();
      await Assert.That(preview.HeldElsewhere).IsFalse().Because("a dry run changes nothing, so it takes no lock");
      await Assert.That(preview.AllKeys()).IsEquivalentTo([key]);
    }

    var afterRelease = await harness.Sweeper.SweepAsync();
    var again = await harness.Sweeper.SweepAsync();

    await Assert.That(afterRelease.AllKeys()).IsEquivalentTo([key]);
    await Assert.That(again.HeldElsewhere).IsFalse().Because("a finished sweep releases the lock");
    await Assert.That(again.AllKeys()).IsEmpty();
  }

  [Test]
  public async Task ASweepThatLosesItsLock_StopsBeforeItsNextBatch_AndSaysSoAsync() {
    var harness = new Harness(batchSize: 1, _personal, _marketing);
    await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.Zero);
    await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.Zero);
    await harness.KeyAsync(DataClass.PersonalData, "Marketing", TimeSpan.FromDays(31));
    // During the first batch the holding is taken away (as a reaper takes a lapsed one), so its next keepalive is refused.
    harness.Eraser.OnErase = async () => {
      harness.Eraser.OnErase = null;
      var held = await harness.Kit.Memory.HoldingsAsync(new LockFilter(SubjectRetentionSweepLock.Definition.Name), CancellationToken.None);
      await harness.Kit.Memory.ReleaseTokensAsync([.. held.Select(h => h.Token)], "expired", "test", CancellationToken.None);
      harness.Advance(TimeSpan.FromMinutes(1));
    };

    var effect = await harness.Sweeper.SweepAsync();

    await Assert.That(effect.LockLost).IsTrue();
    await Assert.That(effect.AllKeys().Count).IsEqualTo(1).Because("the batch in flight finishes; no further batch or policy starts");
    await Assert.That(effect.Policies.Count).IsEqualTo(1);
    await Assert.That(harness.Store.Held.Count).IsEqualTo(2);
  }

  [Test]
  public async Task AFailedErasure_EndsTheSweep_AndReleasesTheLockAsync() {
    var harness = new Harness(_personal);
    var key = await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.FromDays(31));
    harness.Eraser.OnErase = () => {
      harness.Eraser.OnErase = null;
      return Task.FromException(new TimeoutException("the key store did not answer"));
    };

    await Assert.That(async () => await harness.Sweeper.SweepAsync()).Throws<TimeoutException>();
    var next = await harness.Sweeper.SweepAsync();

    await Assert.That(next.HeldElsewhere).IsFalse();
    await Assert.That(next.AllKeys()).IsEquivalentTo([key]);
  }

  [Test]
  public async Task WithNoPolicy_ASweepDoesNothing_AndTakesNoLockAsync() {
    var harness = new Harness();
    await harness.KeyAsync(DataClass.PersonalData, null, TimeSpan.FromDays(4000));

    var effect = await harness.Sweeper.SweepAsync();

    await Assert.That(effect.Policies).IsEmpty();
    await Assert.That(effect.AllKeys()).IsEmpty();
    await Assert.That(harness.Kit.Sink.Events).IsEmpty();
    await Assert.That(harness.Store.Described).IsEmpty();
  }

  [Test]
  public async Task TheSweepLock_IsOneSessionLockForTheWholeServiceDatabaseAsync() {
    var definition = SubjectRetentionSweepLock.Definition;

    await Assert.That(definition.Kind).IsEqualTo(LockKind.Session);
    await Assert.That(definition.Scope).IsEqualTo(LockScope.Global);
    await Assert.That(definition.Name).IsEqualTo("whizbang.subject-retention-sweep");
    await Assert.That(LockDefinitionRegistry.Find(definition.Name)).IsEqualTo(definition)
      .Because("the startup drift report reads every lock from the registry");
  }

  [Test]
  public async Task TheOptions_AreReadFromConfiguration_WithDefaultsForWhatItLeavesOutAsync() {
    var defaults = SubjectRetentionOptions.Read(null);
    var configured = SubjectRetentionOptions.Read(_configuration(
      ("SweepInterval", "06:00:00"), ("BatchSize", "50"),
      ("Policies:0:DataClass", "PersonalData"), ("Policies:0:Period", "30.00:00:00"),
      ("Policies:1:DataClass", "PersonalData"), ("Policies:1:Purpose", "Marketing"), ("Policies:1:Period", "10.00:00:00")));

    await Assert.That(defaults.SweepInterval).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(defaults.BatchSize).IsEqualTo(500);
    await Assert.That(defaults.Policies).IsEmpty();
    await Assert.That(configured.SweepInterval).IsEqualTo(TimeSpan.FromHours(6));
    await Assert.That(configured.BatchSize).IsEqualTo(50);
    await Assert.That(configured.Policies).IsEquivalentTo([_personal, _marketing]);
  }

  [Test]
  [Arguments("SweepInterval", "soon")]
  [Arguments("SweepInterval", "00:00:00")]
  [Arguments("BatchSize", "many")]
  [Arguments("BatchSize", "0")]
  public async Task AnIntervalOrBatchSize_ThatIsNotPositive_StopsTheServiceNamingTheKeyAsync(string key, string value) {
    await Assert.That(() => SubjectRetentionOptions.Read(_configuration((key, value))))
      .Throws<InvalidOperationException>().WithMessageContaining($"{SubjectRetentionOptions.SECTION}:{key}");
  }

  [Test]
  [Arguments("", "30.00:00:00")]
  [Arguments("PersonalData", "never")]
  [Arguments("PersonalData", "00:00:00")]
  [Arguments("PersonalData", null)]
  public async Task APolicy_WithNoClass_OrNoPositivePeriod_StopsTheServiceNamingThePolicyAsync(string dataClass, string? period) {
    await Assert.That(() => SubjectRetentionOptions.Read(_configuration(("Policies:0:DataClass", dataClass), ("Policies:0:Period", period))))
      .Throws<InvalidOperationException>().WithMessageContaining($"{SubjectRetentionOptions.SECTION}:Policies:0");
  }

  [Test]
  public async Task TwoPoliciesForOneClassAndPurpose_AreRefused_AndAnEmptyPurposeIsTheDefaultKeyAsync() {
    var options = new SubjectRetentionOptions();
    options.Policies.Add(new SubjectRetentionPolicy(DataClass.PersonalData, "", _thirtyDays));
    options.Policies.Add(new SubjectRetentionPolicy(DataClass.PersonalData, null, TimeSpan.FromDays(60)));

    await Assert.That(new SubjectRetentionPolicy(DataClass.PersonalData, "", _thirtyDays).Purpose).IsNull();
    await Assert.That(() => options.Validate()).Throws<InvalidOperationException>();
    await Assert.That(() => new SubjectRetentionOptions { SweepInterval = TimeSpan.Zero }.Validate()).Throws<InvalidOperationException>()
      .Because("a value set in code is checked like a configured one");
    await Assert.That(() => new SubjectRetentionOptions { BatchSize = 0 }.Validate()).Throws<InvalidOperationException>();
    await Assert.That(() => new SubjectRetentionPolicy("", null, _thirtyDays)).Throws<ArgumentException>();
    await Assert.That(() => new SubjectRetentionPolicy(DataClass.PersonalData, null, TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task ASweeper_OnTheSystemClock_WithALogger_SweepsTheSameWayAsync() {
    var kit = new LockTestKit();
    var store = new FakeSubjectKeyStore { Now = DateTimeOffset.UnixEpoch };
    var key = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData);
    await store.GetOrCreateManyAsync([key]);
    var options = new SubjectRetentionOptions();
    options.Policies.Add(_personal);
    var sweeper = new SubjectRetentionSweeper(store, new SubjectEraser(store, null, null), kit.Locks, Options.Create(options), timeProvider: null,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<SubjectRetentionSweeper>.Instance);

    var effect = await sweeper.SweepAsync();

    await Assert.That(effect.AllKeys()).IsEquivalentTo([key]).Because("a key created in 1970 is older than any period today");
  }

  private static IConfiguration _configuration(params (string Key, string? Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(
      values.Select(v => new KeyValuePair<string, string?>($"{SubjectRetentionOptions.SECTION}:{v.Key}", v.Value))).Build();

  /// <summary>The service's eraser, with a hook run as each erasure starts.</summary>
  internal sealed class HookEraser(ISubjectEraser inner) : ISubjectEraser {
    public Func<Task>? OnErase { get; set; }

    public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectAsync(subject, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectClassAsync(subject, dataClass, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
        Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectPurposeAsync(subject, dataClass, purpose, dryRun, cancellationToken);

    public async ValueTask<SubjectErasureResult> EraseManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
      if (OnErase is { } hook) {
        await hook();
      }
      return await inner.EraseManyAsync(selector, dryRun, cancellationToken);
    }
  }
}
