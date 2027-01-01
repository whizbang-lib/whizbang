// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The erase API (#2980): each entry point destroys exactly its selector's keys through the key store, a dry run changes
/// nothing and returns exactly what the real erasure then removes (keys and streams), and a fully open selector is refused
/// dry run or not.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectEraser.cs</code-under-test>
public class SubjectEraserTests {
  private static readonly Guid _alice = Guid.CreateVersion7();
  private static readonly Guid _bob = Guid.CreateVersion7();
  private static readonly Guid _aliceStream = Guid.CreateVersion7();
  private static readonly Guid _sharedStream = Guid.CreateVersion7();
  private static readonly Guid _bobStream = Guid.CreateVersion7();
  private static readonly SubjectKeyRef _aliceDefault = new(_alice, DataClass.PersonalData);
  private static readonly SubjectKeyRef _aliceMarketing = new(_alice, DataClass.PersonalData, "Marketing");
  private static readonly SubjectKeyRef _aliceFinancial = new(_alice, DataClass.Financial);
  private static readonly SubjectKeyRef _bobDefault = new(_bob, DataClass.PersonalData);

  private static async Task<FakeSubjectKeyStore> _storeAsync() {
    var store = new FakeSubjectKeyStore();
    await store.GetOrCreateManyAsync([_aliceDefault, _aliceMarketing, _aliceFinancial, _bobDefault]);
    return store;
  }

  private static FakeStreamLocator _locator() => new(new Dictionary<Guid, Guid[]> {
    [_alice] = [_aliceStream, _sharedStream],
    [_bob] = [_bobStream, _sharedStream],
  });

  [Test]
  public async Task ADryRun_ChangesNothing_AndPreviewsExactlyWhatTheErasureThenRemovesAsync() {
    var store = await _storeAsync();
    var bus = new RecordingSignalBus();
    var eraser = new SubjectEraser(store, _locator(), bus);

    var preview = await eraser.EraseSubjectAsync(_alice, dryRun: true);
    var heldAfterPreview = store.Held.Count;
    var publishedAfterPreview = bus.Published.Count;
    var effect = await eraser.EraseSubjectAsync(_alice);

    await Assert.That(preview.DryRun).IsTrue();
    await Assert.That(effect.DryRun).IsFalse();
    await Assert.That(heldAfterPreview).IsEqualTo(4);
    await Assert.That(publishedAfterPreview).IsEqualTo(0);
    await Assert.That(preview.Keys).IsEquivalentTo(effect.Keys);
    await Assert.That(preview.Streams).IsEquivalentTo(effect.Streams);
    await Assert.That(effect.Keys).IsEquivalentTo([_aliceDefault, _aliceMarketing, _aliceFinancial]);
    await Assert.That(effect.Streams).IsEquivalentTo([_aliceStream, _sharedStream]);
    await Assert.That(store.Held).IsEquivalentTo([_bobDefault]);
  }

  [Test]
  public async Task ARealErasure_RingsTheServicesInstances_WithTheFeedsHeadAsync() {
    var store = await _storeAsync();
    var bus = new RecordingSignalBus();

    await new SubjectEraser(store, _locator(), bus).EraseSubjectAsync(_bob);

    await Assert.That(bus.Published.Cast<SubjectErasedSignal>()).IsEquivalentTo([new SubjectErasedSignal("1")]);
  }

  [Test]
  public async Task TheAnnouncer_IsToldOnceAfterARealErasureCommitted_NeverForADryRunOrAnErasureThatRemovedNothingAsync() {
    // #3066: the central service tells every service about an erasure it made in process; the announcer is told only
    // once the store has removed the keys and appended the erasure.
    var store = await _storeAsync();
    var announcer = new RecordingAnnouncer(store);
    var eraser = new SubjectEraser(store, null, null) { Announcer = announcer };

    await eraser.EraseSubjectAsync(_bob, dryRun: true);
    await eraser.EraseSubjectAsync(Guid.CreateVersion7());
    await eraser.EraseSubjectAsync(_bob);
    var withoutAnnouncer = await new SubjectEraser(store, null, null).EraseSubjectAsync(_alice);

    await Assert.That(announcer.HeadsSeen).IsEquivalentTo([1L]).Because("told once, after the erasure was in the feed");
    await Assert.That(withoutAnnouncer.Keys).Count().IsEqualTo(3);
  }

  private sealed class RecordingAnnouncer(FakeSubjectKeyStore store) : ISubjectErasureAnnouncer {
    public List<long> HeadsSeen { get; } = [];

    public async ValueTask AnnounceAsync(CancellationToken cancellationToken = default) =>
      HeadsSeen.Add(await store.GetErasureSequenceAsync(cancellationToken));
  }

  [Test]
  public async Task AnErasureThatRemovesNothing_RingsNoOne_AndLocatesNothingAsync() {
    var store = await _storeAsync();
    var bus = new RecordingSignalBus();
    var locator = _locator();

    var result = await new SubjectEraser(store, locator, bus).EraseSubjectAsync(Guid.CreateVersion7());

    await Assert.That(result.Keys).IsEmpty();
    await Assert.That(result.Streams).IsEmpty();
    await Assert.That(locator.Asked).IsEmpty();
    await Assert.That(bus.Published).IsEmpty();
  }

  [Test]
  public async Task WithNoLocatorAndNoConfiguredBus_TheKeysAreStillErased_AndNoStreamsAreNamedAsync() {
    var store = await _storeAsync();
    var bus = new RecordingSignalBus(configured: false);

    var result = await new SubjectEraser(store, null, bus).EraseSubjectAsync(_bob);
    var withoutBus = await new SubjectEraser(store, null, null).EraseSubjectAsync(_alice);

    await Assert.That(result.Keys).IsEquivalentTo([_bobDefault]);
    await Assert.That(result.Streams).IsEmpty();
    await Assert.That(withoutBus.Keys).Count().IsEqualTo(3);
    await Assert.That(bus.Published).IsEmpty();
  }

  [Test]
  public async Task EachEntryPoint_DestroysTheNarrowestSelector_AndLeavesTheOtherSlicesAsync() {
    var store = await _storeAsync();
    var eraser = new SubjectEraser(store, _locator(), null);

    var purpose = await eraser.EraseSubjectPurposeAsync(_alice, DataClass.PersonalData, "Marketing");
    var afterPurpose = store.Held.ToList();
    var dataClass = await eraser.EraseSubjectClassAsync(_alice, DataClass.PersonalData);
    var afterClass = store.Held.ToList();
    var many = await eraser.EraseManyAsync(new SubjectKeySelector { Classes = [DataClass.Financial] });

    await Assert.That(purpose.Keys).IsEquivalentTo([_aliceMarketing]);
    await Assert.That(afterPurpose).IsEquivalentTo([_aliceDefault, _aliceFinancial, _bobDefault]);
    await Assert.That(dataClass.Keys).IsEquivalentTo([_aliceDefault]);
    await Assert.That(afterClass).IsEquivalentTo([_aliceFinancial, _bobDefault]);
    await Assert.That(many.Keys).IsEquivalentTo([_aliceFinancial]);
    await Assert.That(store.Held).IsEquivalentTo([_bobDefault]);
  }

  [Test]
  public async Task AFullyOpenSelector_IsRefused_DryRunOrNot_AndNothingIsDestroyedAsync() {
    var store = await _storeAsync();
    var eraser = new SubjectEraser(store, _locator(), null);

    await Assert.That(async () => await eraser.EraseManyAsync(new SubjectKeySelector(), dryRun: true)).Throws<ArgumentException>();
    await Assert.That(async () => await eraser.EraseManyAsync(new SubjectKeySelector())).Throws<ArgumentException>();

    await Assert.That(store.Destroyed).IsEmpty();
    await Assert.That(store.Held).Count().IsEqualTo(4);
  }

  [Test]
  public async Task TheRing_CarriesOnlyTheFeedSequence_AndRoundTripsItsPayloadAsync() {
    var ring = SubjectErasedSignal.FromPayload("42");

    await Assert.That(ring.Sequence).IsEqualTo("42");
    await Assert.That(ring.Payload).IsEqualTo("42");
    await Assert.That(SubjectErasedSignal.DeliveryClass).IsEqualTo(Whizbang.Core.Signals.SignalDeliveryClass.Durable);
    await Assert.That(SubjectErasedSignal.Targeting).IsEqualTo(Whizbang.Core.Signals.SignalTargeting.Broadcast);
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    var store = await _storeAsync();
    var eraser = new SubjectEraser(store, null, null);

    await Assert.That(() => new SubjectEraser(null!, null, null)).Throws<ArgumentNullException>();
    await Assert.That(async () => await eraser.EraseManyAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await eraser.EraseSubjectClassAsync(_alice, "")).Throws<ArgumentException>();
    await Assert.That(async () => await eraser.EraseSubjectPurposeAsync(_alice, "", "Marketing")).Throws<ArgumentException>();
    await Assert.That(async () => await eraser.EraseSubjectPurposeAsync(_alice, DataClass.PersonalData, "")).Throws<ArgumentException>();
    await Assert.That(store.Destroyed).IsEmpty();
  }
}
