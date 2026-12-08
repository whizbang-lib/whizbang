// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Tests for hashed lookups on protected perspective model members (#2918): the keyed hash an indexed member stores, the
/// hash a lookup computes, the index keys the leases hold, the drain's and the lens's key prefetch, and the bounded wait a
/// synchronous document reader falls back to.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedIndex.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedTypes.cs</code-under-test>
public class ProtectedIndexTests {
  internal sealed record Member(Guid MemberId, string? Email, string? Phone);

  private static readonly ProtectedMember _email = new("Email", DataClass.PersonalData, "Contact", 0) { Storage = ProtectedStorage.Ciphertext, Indexed = true };
  private static readonly ProtectedMember _phone = new("Phone", DataClass.PersonalData, null, 0) { Storage = ProtectedStorage.Ciphertext };
  private static readonly ProtectedIndexSlice _contact = new(DataClass.PersonalData, "Contact");

  static ProtectedIndexTests() {
    ProtectedTypes.RegisterDocument(typeof(Member), static p => [ProtectedTypes.SubjectIdOf(((Member)p).MemberId)], ["MemberId"], [_email, _phone]);
  }

  private static readonly JsonSerializerOptions _options = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver {
      Modifiers = {
        static info => {
          if (info.Type != typeof(Member)) {
            return;
          }
          foreach (var property in info.Properties) {
            if (property.Name is "Email" or "Phone") {
              property.Get = ProtectedDocuments.Owned(property.Get!);
              property.CustomConverter = new ProtectedDocumentFieldConverter<string?>(
                property.Name == "Email" ? _email : _phone, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string)));
            }
          }
        },
      },
    },
  };

  private static (ProtectedPayloadLeases Leases, FakeSubjectKeyStore Store) _leases(TimeSpan? timeout = null) {
    var store = new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    return (new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()) { IndexKeyStore = store, KeyFetchTimeout = timeout ?? TimeSpan.FromSeconds(10) }, store);
  }

  private static Task<T> _inFlowAsync<T>(ProtectedPayloadLeases leases, Func<T> work) => Task.Run(() => {
    ProtectedDocuments.Use(leases);
    return work();
  });

  [Test]
  public async Task TheAttribute_IndexesNothing_UntilItIsAskedToAsync() {
    await Assert.That(new ProtectedAttribute(DataClass.PersonalData).Indexed).IsFalse();
    await Assert.That(new ProtectedAttribute(DataClass.PersonalData) { Indexed = true }.Indexed).IsTrue();
    await Assert.That(_email.Slice).IsEqualTo(_contact);
  }

  [Test]
  public async Task AnIndexedMember_StoresTheSameHashForTheSameValue_OfAnySubject_AndALookupComputesItAsync() {
    var (leases, _) = _leases();
    await leases.LoadIndexKeysAsync([_contact]);

    var (first, second, other, lookup) = await _inFlowAsync(leases, () => (
      JsonDocument.Parse(JsonSerializer.Serialize(new Member(Guid.CreateVersion7(), "ada@example.com", "1"), _options)),
      JsonDocument.Parse(JsonSerializer.Serialize(new Member(Guid.CreateVersion7(), "ada@example.com", "2"), _options)),
      JsonDocument.Parse(JsonSerializer.Serialize(new Member(Guid.CreateVersion7(), "bob@example.com", "3"), _options)),
      ProtectedIndex.Hash(DataClass.PersonalData, "Contact", "ada@example.com", typeof(string))));

    var hash = first.RootElement.GetProperty("Email").GetProperty("h").GetString();
    await Assert.That(hash).IsNotNull();
    await Assert.That(second.RootElement.GetProperty("Email").GetProperty("h").GetString()).IsEqualTo(hash);
    await Assert.That(other.RootElement.GetProperty("Email").GetProperty("h").GetString()).IsNotEqualTo(hash);
    await Assert.That(lookup).IsEqualTo(hash);
    await Assert.That(first.RootElement.GetProperty("Phone").TryGetProperty("h", out _)).IsFalse()
      .Because("a member not indexed stores no hash");
  }

  [Test]
  public async Task ALookup_HashesNullAsNull_HashesEveryValueOfAList_AndRefusesOutsideAQueryAsync() {
    var (leases, _) = _leases();
    await leases.LoadIndexKeysAsync([_contact]);

    var (none, all, empty) = await _inFlowAsync(leases, () => (
      ProtectedIndex.Hash(DataClass.PersonalData, "Contact", null, typeof(string)),
      ProtectedIndex.HashAll(DataClass.PersonalData, "Contact", new[] { "a", null }, typeof(string)),
      ProtectedIndex.HashAll(DataClass.PersonalData, "Contact", null, typeof(string))));

    await Assert.That(none).IsNull();
    await Assert.That(all.Length).IsEqualTo(2);
    await Assert.That(all[0]).IsNotNull();
    await Assert.That(all[1]).IsNull();
    await Assert.That(empty).IsEmpty();
    await Assert.That(async () => await Task.Run(() => ProtectedIndex.Hash(DataClass.PersonalData, "Contact", "a", typeof(string))))
      .Throws<ProtectedDataException>().WithMessageContaining("outside a lens query");
    await Assert.That(() => ProtectedIndex.Stored("a")).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task IndexKeys_AreLoadedOnce_AndAKeyNotLoadedIsFetchedAndKeptAsync() {
    var (leases, store) = _leases();

    await leases.LoadIndexKeysAsync([]);
    await Assert.That(store.IndexKeyCalls).IsEqualTo(0);
    await leases.LoadIndexKeysAsync([_contact]);
    var first = leases.IndexKeyFor(_contact);
    var other = leases.IndexKeyFor(new ProtectedIndexSlice(DataClass.Financial, null));
    var again = leases.IndexKeyFor(new ProtectedIndexSlice(DataClass.Financial, null));

    await Assert.That(store.IndexKeyCalls).IsEqualTo(2).Because("one load, one fetch of the slice not loaded");
    await Assert.That(again).IsSameReferenceAs(other);
    await Assert.That(first).IsNotSameReferenceAs(other);
  }

  [Test]
  public async Task IndexKeys_WithNoStore_AreRefusedAsync() {
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());

    await Assert.That(async () => await leases.LoadIndexKeysAsync([_contact])).Throws<ProtectedDataException>()
      .WithMessageContaining("Indexed = true");
  }

  [Test]
  public async Task TheDrainsPrefetch_CachesEveryDocumentKeyOfItsSubjects_SoAWriteAsksTheStoreNothingAsync() {
    var (leases, store) = _leases();
    await leases.LoadIndexKeysAsync([_contact]);
    var subject = Guid.CreateVersion7();

    await leases.PrefetchDocumentKeysAsync([new Member(subject, "a", "1"), new Member(subject, "b", "2"), "not protected", null]);
    var asked = store.GetManyCalls + store.GetOrCreateManyCalls;
    await _inFlowAsync(leases, () => JsonSerializer.Serialize(new Member(subject, "ada@example.com", "1"), _options));

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(asked);
    await Assert.That(store.Held).Contains(new SubjectKeyRef(subject, DataClass.PersonalData, "Contact"));
    await Assert.That(leases.BlockingFetches).IsEqualTo(0);
  }

  [Test]
  public async Task APrefetch_OfNoSubjects_OrWithNoKeyStore_DoesNothingAsync() {
    var (leases, store) = _leases();
    var keyless = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());

    await leases.PrefetchDocumentKeysAsync([]);
    await leases.PrefetchDocumentKeysAsync(["nothing protected"]);
    await leases.PrefetchStoredKeysAsync([]);
    await keyless.PrefetchDocumentKeysAsync([new Member(Guid.CreateVersion7(), "a", "1")]);
    await keyless.PrefetchStoredKeysAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)]);

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(0);
  }

  [Test]
  public async Task TheLensesPrefetch_CachesTheKeysItsRowsName_InOneCallAsync() {
    var (leases, store) = _leases();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    await store.GetOrCreateManyAsync([reference]);

    await leases.PrefetchStoredKeysAsync([reference]);
    var asked = store.GetManyCalls;
    var key = leases.KeyForRead(reference);

    await Assert.That(key).IsNotNull();
    await Assert.That(store.GetManyCalls).IsEqualTo(asked).Because("the read finds the key cached");
  }

  [Test]
  public async Task ASynchronousRead_OfAKeyNotCached_IsCounted_AndWaitsForTheStoreAsync() {
    var pending = new PendingStore();
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(pending, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()),
      new AesGcmFieldCipher());
    // The store answers only once the reader is counted as waiting: no clock decides the order.
    var answer = Task.Run(() => {
      SpinWait.SpinUntil(() => leases.BlockingFetches > 0);
      pending.Answer();
    });

    var key = leases.KeyForRead(new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health));
    await answer;

    await Assert.That(key).IsNull().Because("the store holds no such key");
    await Assert.That(leases.BlockingFetches).IsEqualTo(1);
  }

  [Test]
  public async Task ASynchronousRead_TheStoreNeverAnswers_FailsOnceTheTimeoutPassesAsync() {
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new PendingStore(), Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()),
      new AesGcmFieldCipher()) { KeyFetchTimeout = TimeSpan.FromMilliseconds(1) };

    await Assert.That(() => leases.KeyForRead(new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)))
      .Throws<ProtectedDataException>().WithMessageContaining("did not answer");
  }

  [Test]
  public async Task TheKeyFetchTimeout_ComesFromConfiguration_AndAValueThatIsNoTimeSpanIsRefusedAsync() {
    static IConfiguration Config(string value) => new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DataProtection:KeyFetchTimeout"] = value }).Build();

    await Assert.That(new DataProtectionOptions().KeyFetchTimeout).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(DataProtectionOptions.Read(Config("00:00:03")).KeyFetchTimeout).IsEqualTo(TimeSpan.FromSeconds(3));
    await Assert.That(() => DataProtectionOptions.Read(Config("soon"))).Throws<InvalidOperationException>()
      .WithMessageContaining("Whizbang:DataProtection:KeyFetchTimeout");
    await Assert.That(() => DataProtectionOptions.Read(Config("00:00:00"))).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task TheRegistry_KnowsItsDocuments_TheirSlices_AndTheirIndexedSlicesAsync() {
    await Assert.That(ProtectedTypes.IsDocument(typeof(Member))).IsTrue();
    await Assert.That(ProtectedTypes.IsDocument(typeof(string))).IsFalse();
    await Assert.That(ProtectedTypes.DocumentSlices()).Contains(new ProtectedIndexSlice(DataClass.PersonalData, null));
    await Assert.That(ProtectedTypes.IndexedSlices()).Contains(_contact);
    await Assert.That(ProtectedTypes.IndexedSlices()).DoesNotContain(new ProtectedIndexSlice(DataClass.PersonalData, null));
    await Assert.That(ProtectedTypes.MemberOf(typeof(Member), "Email")).IsEqualTo(_email);
    await Assert.That(ProtectedTypes.MemberOf(typeof(Member), "MemberId")).IsNull();
    await Assert.That(ProtectedTypes.MemberOf(typeof(string), "Length")).IsNull();
  }

  [Test]
  public async Task NoConfiguration_ReadsTheDefaults_AndTheDocumentConverterRefusesNullsAsync() {
    var defaults = DataProtectionOptions.Read(null);
    var info = (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string));

    await Assert.That(defaults.DefaultProjectionStorage).IsEqualTo(ProtectedStorage.Ciphertext);
    await Assert.That(defaults.KeyFetchTimeout).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(() => new ProtectedDocumentFieldConverter<string?>(null!, info)).Throws<ArgumentNullException>();
    await Assert.That(() => new ProtectedDocumentFieldConverter<string?>(_email, null!)).Throws<ArgumentNullException>();
  }

  /// <summary>A key store whose reads answer only when told to.</summary>
  private sealed class PendingStore : ISubjectKeyStore {
    private readonly TaskCompletionSource<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> _answer =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Answer() => _answer.SetResult(new Dictionary<SubjectKeyRef, SubjectKey>());

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      new(_answer.Task);

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      new(_answer.Task);

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
