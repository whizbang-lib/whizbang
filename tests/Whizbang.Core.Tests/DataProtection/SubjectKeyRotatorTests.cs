// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Tests.Observability;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// #3089: <see cref="SubjectKeyRotator"/> over in-memory stores. A rotation makes a new version of every key a selector
/// matches; a re-encryption re-seals every document under an earlier version, its dry run is exactly its effect, it passes
/// again over a document changed concurrently, stops for a subject erased meanwhile, and retires the earlier versions only
/// when asked, once nothing is left under them and the key cache's maximum age has passed since the rotation.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyRotator.cs</code-under-test>
public class SubjectKeyRotatorTests {
  private static readonly TimeSpan _maxAge = TimeSpan.FromMinutes(15);
  private static readonly AesGcmFieldCipher _cipher = new();

  private sealed class Harness : IDisposable {
    public FakeSubjectKeyStore Store { get; } = new();
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    public InMemoryDocuments Documents { get; } = new();
    public TestMeterFactory Meters { get; } = new();
    public SubjectDataProtectionMetrics Metrics { get; }
    public SubjectKeyRotator Rotator { get; }

    public Harness(bool withDriver = true) {
      Metrics = new SubjectDataProtectionMetrics(Meters, Clock);
      var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
      Rotator = new SubjectKeyRotator(Store, _cipher, _maxAge, withDriver ? Documents : null, scopes, Metrics, Clock);
    }

    // A key created now, and an event that seals a value under its current version.
    public async Task<SubjectKeyRef> SealedEventAsync(Guid eventId, string value, DataClassKey? key = null) {
      var reference = key?.Reference ?? new SubjectKeyRef(Guid.CreateVersion7(), DataClass.PersonalData);
      Store.Now = Clock.GetUtcNow();
      var current = (await Store.GetOrCreateManyAsync([reference]))[reference];
      Documents.Add(new SealedDocumentId(SealedDocumentKind.Event, "wh_event_store", eventId), _document(current, value));
      return reference;
    }

    public async Task RotateAsync(params SubjectKeyRef[] refs) {
      Store.Now = Clock.GetUtcNow();
      await Store.RotateManyAsync(refs);
    }

    public void Dispose() => Meters.Dispose();

    private static string _document(SubjectKey key, string value) {
      var envelope = _cipher.Encrypt(key, JsonSerializer.SerializeToUtf8Bytes(value));
      return new JsonObject {
        ["Value"] = new JsonObject {
          ["dek"] = envelope.DekId,
          ["ver"] = envelope.KeyVersion,
          ["alg"] = envelope.Algorithm,
          ["nonce"] = Convert.ToBase64String(envelope.Nonce),
          ["ct"] = Convert.ToBase64String(envelope.Ciphertext),
        },
      }.ToJsonString();
    }
  }

  internal sealed record DataClassKey(SubjectKeyRef Reference);


  private static int _versionOf(string json) => JsonNode.Parse(json)!["Value"]!["ver"]!.GetValue<int>();

  [Test]
  public async Task Rotate_MakesANewVersionOfEveryKeyTheSelectorMatches_AndItsDryRunChangesNothingAsync() {
    using var harness = new Harness();
    var first = await harness.SealedEventAsync(Guid.CreateVersion7(), "a");
    var second = await harness.SealedEventAsync(Guid.CreateVersion7(), "b");
    var selector = new SubjectKeySelector { Subjects = [first.Subject, second.Subject] };

    var preview = await harness.Rotator.RotateAsync(selector, dryRun: true);
    var afterPreview = await harness.Store.GetManyAsync([first]);
    var rotated = await harness.Rotator.RotateAsync(selector);

    await Assert.That(preview.DryRun).IsTrue();
    await Assert.That(preview.Rotated).IsEquivalentTo([new SubjectKeyVersion(first, 2), new SubjectKeyVersion(second, 2)]);
    await Assert.That(afterPreview[first].Version).IsEqualTo(1);
    await Assert.That(rotated.DryRun).IsFalse();
    await Assert.That(rotated.Rotated).IsEquivalentTo(preview.Rotated).Because("the dry run is exactly the rotation");
    await Assert.That(harness.Metrics.VersionsCreated).IsEqualTo(2);
    await Assert.That(async () => await harness.Rotator.RotateAsync(new SubjectKeySelector())).Throws<ArgumentException>();
    await Assert.That(async () => await harness.Rotator.RotateAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Reencrypt_ReSealsEveryDocumentUnderAnEarlierVersion_ItsDryRunIsItsEffect_AndRetiresOnceTheMaxAgeHasPassedAsync() {
    using var harness = new Harness();
    var key = await harness.SealedEventAsync(Guid.CreateVersion7(), "a");
    await harness.SealedEventAsync(Guid.CreateVersion7(), "b", new DataClassKey(key));
    var untouched = await harness.SealedEventAsync(Guid.CreateVersion7(), "never rotated");
    await harness.RotateAsync(key);
    var rotatedAt = harness.Clock.GetUtcNow();
    var selector = new SubjectKeySelector { Subjects = [key.Subject, untouched.Subject] };

    var preview = await harness.Rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { DryRun = true, Retire = true });
    var unchanged = harness.Documents.Json.Values.Count(json => _versionOf(json) == 1);
    var early = await harness.Rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { Retire = true });
    harness.Clock.Advance(_maxAge);
    var late = await harness.Rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { Retire = true });

    await Assert.That(preview.DryRun).IsTrue();
    await Assert.That(preview.Documents.Count).IsEqualTo(2);
    await Assert.That(preview.Remaining).IsEqualTo(2);
    await Assert.That(unchanged).IsEqualTo(3).Because("a dry run changes nothing");
    await Assert.That(early.Documents).IsEquivalentTo(preview.Documents).Because("the dry run is exactly the effect");
    await Assert.That(early.Remaining).IsEqualTo(0);
    await Assert.That(early.Retired).IsEmpty().Because("another process may still seal under version 1 until the maximum age has passed");
    await Assert.That(early.RetireAfter).IsEqualTo(rotatedAt + _maxAge);
    await Assert.That(harness.Documents.Json.Values.Count(json => _versionOf(json) == 2)).IsEqualTo(2);
    await Assert.That(late.Documents).IsEmpty().Because("nothing re-encrypted is found again");
    await Assert.That(late.Retired).IsEquivalentTo([new SubjectKeyVersion(key, 1)]);
    await Assert.That(late.RetireAfter).IsNull();
    await Assert.That((await harness.Store.GetKeyVersionsAsync([key]))[key].Select(static k => k.Version)).IsEquivalentTo([2]);
    await Assert.That(harness.Documents.Records.Count).IsEqualTo(2).Because("each run, not the dry run, is recorded");
    await Assert.That(harness.Documents.Records[0].Events).IsEqualTo(2);
    await Assert.That(harness.Documents.Records[0].SubjectCount).IsEqualTo(2);
    await Assert.That(harness.Documents.Records[1].VersionsRetired).IsEqualTo(1);
    await Assert.That(harness.Metrics.Reencrypted(SealedDocumentKind.Event)).IsEqualTo(2);
  }

  [Test]
  public async Task Reencrypt_PassesAgainOverADocumentChangedConcurrently_AndLeavesItRemainingWhenPassesRunOutAsync() {
    using var harness = new Harness();
    var key = await harness.SealedEventAsync(Guid.CreateVersion7(), "a");
    await harness.RotateAsync(key);
    harness.Documents.ChangeBeforeReplace = 1;

    var stopped = await harness.Rotator.ReencryptAsync(SubjectKeySelector.ForSubject(key.Subject),
      new SubjectKeyReencryptionOptions { MaxPasses = 1, Retire = true });
    harness.Documents.ChangeBeforeReplace = 1;
    var finished = await harness.Rotator.ReencryptAsync(SubjectKeySelector.ForSubject(key.Subject));

    await Assert.That(stopped.ChangedConcurrently).IsEqualTo(1);
    await Assert.That(stopped.Remaining).IsEqualTo(1);
    await Assert.That(stopped.Retired).IsEmpty().Because("a version with a document still under it is never retired");
    await Assert.That(finished.ChangedConcurrently).IsEqualTo(1);
    await Assert.That(finished.Documents.Count).IsEqualTo(1).Because("the next pass re-reads the changed document and re-encrypts it");
    await Assert.That(finished.Remaining).IsEqualTo(0);
    await Assert.That(_versionOf(harness.Documents.Json.Values.Single())).IsEqualTo(2);
  }

  [Test]
  public async Task AnErasureMidRun_Wins_TheRunStopsForItsSubject_AndCreatesNoKeyAsync() {
    using var harness = new Harness();
    // Fixed, ordered ids: the run reads documents in id order, and v7 ids made within one millisecond sort at random.
    var erased = await harness.SealedEventAsync(new Guid("00000000-0000-7000-8000-000000000001"), "erased");
    var kept = await harness.SealedEventAsync(new Guid("00000000-0000-7000-8000-000000000002"), "kept");
    await harness.SealedEventAsync(new Guid("00000000-0000-7000-8000-000000000003"), "erased too", new DataClassKey(erased));
    await harness.RotateAsync(erased, kept);
    harness.Documents.OnReplace = async () => await harness.Store.DestroyManyAsync(SubjectKeySelector.ForSubject(erased.Subject));

    var run = await harness.Rotator.ReencryptAsync(new SubjectKeySelector { Subjects = [erased.Subject, kept.Subject] },
      new SubjectKeyReencryptionOptions { BatchSize = 1, Retire = true });

    await Assert.That(run.Erased).IsEquivalentTo([erased]);
    await Assert.That(run.Documents.Count).IsEqualTo(2).Because("the first document is rewritten before the erasure; the erased subject's other one is not");
    await Assert.That((await harness.Store.GetManyAsync([erased])).Count).IsEqualTo(0).Because("a re-encryption never re-creates a key");
    await Assert.That(harness.Documents.Json.Values.Count(json => _versionOf(json) == 1)).IsEqualTo(1);
  }

  [Test]
  public async Task ASelectorNamingNoSubject_IsRecordedWithoutASubjectCount_AndItsClassesAndPurposesAsync() {
    using var harness = new Harness();
    var key = await harness.SealedEventAsync(Guid.CreateVersion7(), "a");
    await harness.RotateAsync(key);
    var selector = new SubjectKeySelector { Classes = [DataClass.PersonalData], Purposes = [null] };

    var run = await harness.Rotator.ReencryptAsync(selector);

    await Assert.That(run.Documents.Count).IsEqualTo(1);
    await Assert.That(harness.Documents.Records.Single().SubjectCount).IsNull();
    await Assert.That(harness.Documents.Records.Single().Classes!.Single()).IsEqualTo(DataClass.PersonalData);
  }

  [Test]
  public async Task AVersionTheStoreNoLongerKeeps_IsCountedUnreadable_AndLeftAsItIsAsync() {
    using var harness = new Harness();
    var key = await harness.SealedEventAsync(Guid.CreateVersion7(), "a");
    await harness.RotateAsync(key);
    await harness.RotateAsync(key);
    await harness.Store.RetireVersionsAsync([new SubjectKeyVersion(key, 1)]);

    var run = await harness.Rotator.ReencryptAsync(SubjectKeySelector.ForSubject(key.Subject));

    await Assert.That(run.Unreadable).IsEqualTo(1);
    await Assert.That(run.Documents).IsEmpty();
    await Assert.That(run.Remaining).IsEqualTo(0);
    await Assert.That(_versionOf(harness.Documents.Json.Values.Single())).IsEqualTo(1);
  }

  [Test]
  public async Task Reencrypt_WithoutAStorageDriver_IsRefused_AndBadArgumentsAreRefusedAsync() {
    using var withoutDriver = new Harness(withDriver: false);
    using var harness = new Harness();
    var selector = SubjectKeySelector.ForSubject(Guid.CreateVersion7());

    await Assert.That(async () => await withoutDriver.Rotator.ReencryptAsync(selector)).Throws<InvalidOperationException>()
      .WithMessageContaining("storage driver");
    await Assert.That(async () => await harness.Rotator.ReencryptAsync(new SubjectKeySelector())).Throws<ArgumentException>();
    await Assert.That(async () => await harness.Rotator.ReencryptAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await harness.Rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { BatchSize = 0 }))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await harness.Rotator.ReencryptAsync(selector, new SubjectKeyReencryptionOptions { MaxPasses = 0 }))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That((await harness.Rotator.ReencryptAsync(selector)).Documents).IsEmpty().Because("a subject with no keys has nothing to re-encrypt");
  }

  [Test]
  public async Task TheConstructor_RefusesMissingDependenciesAsync() {
    using var harness = new Harness();
    var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    await Assert.That(() => new SubjectKeyRotator(null!, _cipher, _maxAge, null, scopes, harness.Metrics)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectKeyRotator(harness.Store, null!, _maxAge, null, scopes, harness.Metrics)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectKeyRotator(harness.Store, _cipher, _maxAge, null, null!, harness.Metrics)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectKeyRotator(harness.Store, _cipher, _maxAge, null, scopes, null!)).Throws<ArgumentNullException>();
    await Assert.That(new SubjectKeyRotator(harness.Store, _cipher, _maxAge, null, scopes, harness.Metrics)).IsNotNull()
      .Because("the clock is optional");
  }

  /// <summary>Documents in memory, replaced only when unchanged; can change one before a replace, or act on each.</summary>
  internal sealed class InMemoryDocuments : ISubjectKeyReencryptionStore {
    public Dictionary<SealedDocumentId, string> Json { get; } = [];
    public List<SubjectKeyReencryptionRecord> Records { get; } = [];
    public int ChangeBeforeReplace { get; set; }
    public Func<Task>? OnReplace { get; set; }

    public void Add(SealedDocumentId id, string json) => Json[id] = json;

    public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<Guid>>([]);

    public ValueTask<IReadOnlyList<SealedDocument>> ReadEventsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<SealedDocument>>([.. Json.OrderBy(static p => p.Key.Id).Select(static p => new SealedDocument(p.Key, p.Value))]);

    public ValueTask<IReadOnlyList<SealedDocument>> ReadRowsAsync(string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid> subjects,
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<SealedDocument>>([]);

    public ValueTask<IReadOnlyList<SealedDocument>> ReadSnapshotsAsync(string perspectiveName, IReadOnlyCollection<Guid> streams,
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<SealedDocument>>([]);

    public async ValueTask<bool> ReplaceAsync(SealedDocument document, string json, CancellationToken cancellationToken = default) {
      if (OnReplace is { } act) {
        await act();
      }
      if (ChangeBeforeReplace > 0) {
        ChangeBeforeReplace--;
        // A concurrent write: the same value, sealed again by a writer still on the earlier version.
        var node = JsonNode.Parse(Json[document.Id])!;
        node["Writes"] = (node["Writes"]?.GetValue<int>() ?? 0) + 1;
        Json[document.Id] = node.ToJsonString();
      }
      if (Json[document.Id] != document.Json) {
        return false;
      }
      Json[document.Id] = json;
      return true;
    }

    public ValueTask RecordAsync(SubjectKeyReencryptionRecord record, CancellationToken cancellationToken = default) {
      Records.Add(record);
      return ValueTask.CompletedTask;
    }
  }
}
