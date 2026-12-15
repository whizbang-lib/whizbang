// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Tests for <see cref="ProtectedDocumentFieldConverter{T}"/> and <see cref="ProtectedDocuments"/>, wired into a resolver the
/// way the generated JSON context wires a perspective model: the converter on each protected member, the object callbacks on
/// the type. Each test names the leases of its own flow, as the perspective pipeline does.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocumentFieldConverter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocuments.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedEnvelopeJson.cs</code-under-test>
public class ProtectedDocumentFieldConverterTests {
  internal sealed record Account(Guid AccountId, string? Email, string? Nickname, int Score, string Region);

  internal sealed record Unowned(string? Email);

  internal sealed record Alias(string? Nickname);

  internal sealed record Loose(string? Email);

  internal sealed record Card(Guid CardId, string? Nickname);

  private static readonly ProtectedMember _email = new("Email", DataClass.PersonalData, "Contact", 0) { Storage = ProtectedStorage.Ciphertext };
  private static readonly ProtectedMember _nickname = new("Nickname", DataClass.PersonalData, null, 0) { Storage = ProtectedStorage.Plaintext };
  private static readonly ProtectedMember _score = new("Score", DataClass.Financial, null, 0);

  static ProtectedDocumentFieldConverterTests() {
    ProtectedTypes.Register(typeof(Account), static p => [ProtectedTypes.SubjectIdOf(((Account)p).AccountId)], ["AccountId"],
      [_email, _nickname, _score]);
    ProtectedTypes.Register(typeof(Card), static p => [ProtectedTypes.SubjectIdOf(((Card)p).CardId)], ["CardId"], [_nickname]);
  }

  private static readonly JsonSerializerOptions _options = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver {
      Modifiers = {
        static info => {
          if (info.Type != typeof(Account) && info.Type != typeof(Unowned) && info.Type != typeof(Alias) && info.Type != typeof(Loose)
              && info.Type != typeof(Card)) {
            return;
          }
          foreach (var property in info.Properties) {
            // Loose's member is left unwrapped: a converter used where the generator did not wire it.
            if (info.Type != typeof(Loose) && property.Name is "Email" or "Nickname" or "Score") {
              property.Get = ProtectedDocuments.Owned(property.Get!);
            }
            property.CustomConverter = property.Name switch {
              "Email" => new ProtectedDocumentFieldConverter<string?>(_email, _info<string?>()),
              "Nickname" => new ProtectedDocumentFieldConverter<string?>(_nickname, _info<string?>()),
              "Score" => new ProtectedDocumentFieldConverter<int>(_score, _info<int>()),
              _ => property.CustomConverter,
            };
          }
        },
      },
    },
  };

  private static JsonTypeInfo<T> _info<T>() => (JsonTypeInfo<T>)JsonSerializerOptions.Default.GetTypeInfo(typeof(T));

  private static readonly Guid _subject = Guid.CreateVersion7();
  private static readonly Account _account = new(_subject, "ada@example.com", "Ada", 97, "GB");

  private static (ProtectedPayloadLeases Leases, FakeSubjectKeyStore Store, SubjectKeyCache Cache) _leases(
      ProtectedStorage defaultStorage = ProtectedStorage.Ciphertext, FakeSubjectKeyStore? store = null) {
    store ??= new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    return (new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()) { DefaultProjectionStorage = defaultStorage }, store, cache);
  }

  // Each write and read runs in a flow of its own, as a perspective worker's or a lens query's does: the leases a flow names
  // never leak into another.
  private static Task<string> _writeAsync(ProtectedPayloadLeases? leases, object value) => Task.FromResult(ProtectedFlow.Run(() => {
    if (leases is not null) {
      ProtectedDocuments.Use(leases);
    }
    return JsonSerializer.Serialize(value, _options);
  }));

  private static Task<T?> _readAsync<T>(ProtectedPayloadLeases? leases, string json) => Task.FromResult(ProtectedFlow.Run(() => {
    if (leases is not null) {
      ProtectedDocuments.Use(leases);
    }
    return JsonSerializer.Deserialize<T>(json, _options);
  }));

  [Test]
  public async Task Write_UnderTheShippedDefault_SealsEveryMemberButAnExplicitPlaintextOne_NamingItsKeyAsync() {
    var (leases, _, _) = _leases();

    var json = await _writeAsync(leases, _account);

    await Assert.That(json).DoesNotContain("ada@example.com");
    using var document = JsonDocument.Parse(json);
    var email = document.RootElement.GetProperty("Email");
    var score = document.RootElement.GetProperty("Score");
    await Assert.That(email.GetProperty("ct").GetString()).IsNotNull();
    await Assert.That(email.GetProperty("sub").GetGuid()).IsEqualTo(_subject);
    await Assert.That(email.GetProperty("cls").GetString()).IsEqualTo(DataClass.PersonalData);
    await Assert.That(email.GetProperty("pur").GetString()).IsEqualTo("Contact");
    await Assert.That(score.ValueKind).IsEqualTo(JsonValueKind.Object).Because("a member naming no storage takes the default, ciphertext");
    await Assert.That(score.TryGetProperty("pur", out _)).IsFalse().Because("a class's default key has no purpose");
    await Assert.That(document.RootElement.GetProperty("Nickname").GetString()).IsEqualTo("Ada");
    await Assert.That(document.RootElement.GetProperty("Region").GetString()).IsEqualTo("GB");
  }

  [Test]
  public async Task Read_InThePipeline_ReturnsThePlaintextAsync() {
    var (leases, _, _) = _leases();
    var json = await _writeAsync(leases, _account);

    await Assert.That(await _readAsync<Account>(leases, json)).IsEqualTo(_account);
  }

  [Test]
  public async Task Write_UnderAPlaintextDefault_LeavesDefaultMembersReadable_AndAnExplicitCiphertextSealedAsync() {
    var (leases, _, _) = _leases(ProtectedStorage.Plaintext);

    var json = await _writeAsync(leases, _account);

    using var document = JsonDocument.Parse(json);
    await Assert.That(document.RootElement.GetProperty("Score").GetInt32()).IsEqualTo(97);
    await Assert.That(document.RootElement.GetProperty("Email").ValueKind).IsEqualTo(JsonValueKind.Object);
    await Assert.That(await _readAsync<Account>(leases, json)).IsEqualTo(_account);
  }

  [Test]
  [Arguments(ProtectedStorage.Ciphertext, ProtectedStorage.Plaintext)]
  [Arguments(ProtectedStorage.Plaintext, ProtectedStorage.Ciphertext)]
  public async Task FlippingTheDefault_ReadsEveryRowAlreadyWritten_AndRewritesInTheNewFormAsync(ProtectedStorage before, ProtectedStorage after) {
    var store = new FakeSubjectKeyStore();
    var (writtenUnder, _, _) = _leases(before, store);
    var (readUnder, _, _) = _leases(after, store);
    var old = await _writeAsync(writtenUnder, _account);

    var read = await _readAsync<Account>(readUnder, old);
    var rewritten = await _writeAsync(readUnder, read!);

    await Assert.That(read).IsEqualTo(_account);
    using var document = JsonDocument.Parse(rewritten);
    await Assert.That(document.RootElement.GetProperty("Score").ValueKind)
      .IsEqualTo(after == ProtectedStorage.Plaintext ? JsonValueKind.Number : JsonValueKind.Object);
    await Assert.That(await _readAsync<Account>(readUnder, rewritten)).IsEqualTo(_account);
  }

  [Test]
  public async Task Read_AfterAClassIsDestroyed_RedactsItsMembers_AndKeepsTheRestAsync() {
    var (leases, store, cache) = _leases();
    var json = await _writeAsync(leases, _account);
    cache.Revoke(await store.DestroyManyAsync(SubjectKeySelector.ForClass(_subject, DataClass.PersonalData)));

    var read = await _readAsync<Account>(leases, json);

    await Assert.That(read).IsEqualTo(_account with { Email = null });
  }

  [Test]
  public async Task Read_OfAValueSealedUnderAKeySinceDestroyedAndCreatedAgain_IsRedactedAsync() {
    var (leases, store, cache) = _leases();
    var json = await _writeAsync(leases, _account);
    cache.Revoke(await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject)));
    await _writeAsync(leases, _account);

    var read = await _readAsync<Account>(leases, json);

    await Assert.That(read).IsEqualTo(_account with { Email = null, Score = 0 });
  }

  /// <summary>
  /// #3089: a document written before its key was rotated still reads, through the cache and through an entered lease, with
  /// the version each value's envelope pins; a document written after uses the new version.
  /// </summary>
  [Test]
  public async Task Read_OfAValueSealedUnderAnEarlierVersion_OpensWithTheVersionItPinsAsync() {
    var (leases, store, cache) = _leases();
    var before = await _writeAsync(leases, _account);
    var refs = ProtectedTypes.ReadRefsFor(typeof(Account), [_subject]);
    cache.Forget([.. (await store.RotateManyAsync(refs)).Keys]);
    var after = await _writeAsync(leases, _account);
    await using var held = await cache.AcquireAsync(refs);

    var throughTheCache = await _readAsync<Account>(leases, before);
    var throughALease = ProtectedFlow.Run(() => {
      using (SubjectKeyLeaseScope.Enter(held, new AesGcmFieldCipher())) {
        return JsonSerializer.Deserialize<Account>(before, _options);
      }
    });

    using var written = JsonDocument.Parse(after);
    await Assert.That(written.RootElement.GetProperty("Email").GetProperty("ver").GetInt32()).IsEqualTo(2);
    await Assert.That(throughTheCache).IsEqualTo(_account);
    await Assert.That(throughALease).IsEqualTo(_account);
    await Assert.That(await _readAsync<Account>(leases, after)).IsEqualTo(_account);
  }

  [Test]
  public async Task Read_UnderAnEnteredLeaseHoldingTheKey_OpensFromIt_WithoutAskingTheStoreAsync() {
    var (leases, store, cache) = _leases();
    var json = await _writeAsync(leases, _account);
    await using var held = await cache.AcquireAsync(ProtectedTypes.ReadRefsFor(typeof(Account), [_subject]));
    var asked = store.GetManyCalls + store.GetOrCreateManyCalls;

    var read = ProtectedFlow.Run(() => {
      using (SubjectKeyLeaseScope.Enter(held, new AesGcmFieldCipher())) {
        return JsonSerializer.Deserialize<Account>(json, _options);
      }
    });

    await Assert.That(read).IsEqualTo(_account);
    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(asked);
  }

  [Test]
  public async Task Write_UnderAnEnteredLeaseHoldingTheKeys_SealsWithThem_WithoutAskingTheStoreAsync() {
    var (leases, store, cache) = _leases();
    await using var held = await cache.AcquireOrCreateAsync(ProtectedTypes.WriteRefsOf(_account));
    var asked = store.GetManyCalls + store.GetOrCreateManyCalls;

    var json = ProtectedFlow.Run(() => {
      ProtectedDocuments.Use(leases);
      using (SubjectKeyLeaseScope.Enter(held, new AesGcmFieldCipher())) {
        return JsonSerializer.Serialize(_account, _options);
      }
    });

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(asked);
    await Assert.That(await _readAsync<Account>(leases, json)).IsEqualTo(_account);
  }

  [Test]
  public async Task Read_UnderAnEnteredLeaseWithoutTheKey_OpensFromTheCacheAsync() {
    var (leases, _, cache) = _leases();
    var json = await _writeAsync(leases, _account);
    await using var unrelated = await cache.AcquireOrCreateAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Other)]);

    var read = ProtectedFlow.Run(() => {
      ProtectedDocuments.Use(leases);
      using (SubjectKeyLeaseScope.Enter(unrelated, new AesGcmFieldCipher())) {
        return JsonSerializer.Deserialize<Account>(json, _options);
      }
    });

    await Assert.That(read).IsEqualTo(_account);
  }

  [Test]
  public async Task Write_OutsideThePipeline_Throws_RatherThanWritePlaintextAsync() {
    await Assert.That(async () => await _writeAsync(null, _account))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("Email");
  }

  [Test]
  public async Task Write_OfOnlyAnExplicitPlaintextMember_NeedsNoLeasesAsync() {
    var json = await _writeAsync(null, new Alias("Ada"));

    await Assert.That(json).IsEqualTo("""{"Nickname":"Ada"}""");
  }

  [Test]
  public async Task Read_OfASealedValueOutsideThePipeline_Throws_ButAPlaintextOneReadsAsync() {
    var (leases, _, _) = _leases();
    var json = await _writeAsync(leases, _account);

    await Assert.That(async () => await _readAsync<Account>(null, json)).Throws<ProtectedDataException>();
    await Assert.That(await _readAsync<Account>(null, """{"AccountId":"00000000-0000-0000-0000-000000000001","Email":"a@b","Nickname":"n","Score":3,"Region":"GB"}"""))
      .IsEqualTo(new Account(Guid.Parse("00000000-0000-0000-0000-000000000001"), "a@b", "n", 3, "GB"));
  }

  [Test]
  [Arguments("")]
  [Arguments(",\"sub\":\"00000000-0000-0000-0000-000000000001\"")]
  public async Task Read_OfAMessagesSealedForm_InADocument_ThrowsAsync(string partialKey) {
    var (leases, _, _) = _leases();
    var json = $$"""{"AccountId":"00000000-0000-0000-0000-000000000001","Email":{"dek":"00000000-0000-0000-0000-000000000002","ver":1,"alg":"A256GCM","nonce":"AA==","ct":"AA=="{{partialKey}}},"Nickname":null,"Score":1,"Region":"GB"}""";

    await Assert.That(async () => await _readAsync<Account>(leases, json))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("names no key");
  }

  [Test]
  public async Task Write_WithNoKeyStore_ThrowsNamingTheMissingStoreAsync() {
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());

    await Assert.That(async () => await _writeAsync(leases, _account))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("no subject key store is registered");
  }

  [Test]
  public async Task Write_WithTheSubjectUnset_ThrowsAsync() {
    var (leases, _, _) = _leases();

    await Assert.That(async () => await _writeAsync(leases, _account with { AccountId = Guid.Empty }))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("subject id is not set");
  }

  [Test]
  public async Task Write_OfAMemberOutsideTheModelThatDeclaresIt_ThrowsAsync() {
    var (leases, _, _) = _leases();

    await Assert.That(async () => await _writeAsync(leases, new Unowned("x@example.com")))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("outside the model that declares it");
    await Assert.That(async () => await _writeAsync(leases, new Loose("x@example.com")))
      .Throws<ProtectedDataException>()
      .WithMessageContaining("outside the model that declares it");
  }

  [Test]
  public async Task Write_OfAPlaintextMember_LeavesNoOwnerForAConverterWrittenNextOnTheSameThreadAsync() {
    var (leases, _, _) = _leases();

    var refused = ProtectedFlow.Run(() => {
      ProtectedDocuments.Use(leases);
      JsonSerializer.Serialize(new Card(Guid.CreateVersion7(), "Ada"), _options);
      return Assert.Throws<ProtectedDataException>(() => JsonSerializer.Serialize(new Loose("x@example.com"), _options));
    });

    await Assert.That(refused.Message).Contains("outside the model that declares it")
      .Because("a value is never sealed under the subject of a model written before it");
  }

  [Test]
  public async Task Write_OfANullMember_WritesNull_AndNamesNoOwnerForTheNextAsync() {
    var (leases, _, _) = _leases();

    var json = ProtectedFlow.Run(() => {
      ProtectedDocuments.Use(leases);
      var written = JsonSerializer.Serialize(_account with { Email = null }, _options);
      // On the same thread, a converter the generator did not wire finds no owner left behind by the null.
      return (written, refused: Assert.Throws<ProtectedDataException>(() => JsonSerializer.Serialize(new Loose("x@example.com"), _options)));
    });

    await Assert.That(json.written).Contains("\"Email\":null");
    await Assert.That(json.refused.Message).Contains("outside the model that declares it");
  }

  [Test]
  public async Task CollectKeyReferences_FindsEverySealedValueAnyDepth_AndSkipsAMessagesFormAsync() {
    var subject = Guid.CreateVersion7();
    var stored = JsonElement.Parse($$$"""
      {"a":{"dek":"{{{Guid.CreateVersion7()}}}","ct":"AA==","sub":"{{{subject}}}","cls":"Health","pur":"Care"},
       "b":[{"inner":{"dek":"{{{Guid.CreateVersion7()}}}","ct":"AA==","sub":"{{{subject}}}","cls":"Financial"}}, 3, "text", null],
       "c":{"dek":"{{{Guid.CreateVersion7()}}}","ct":"AA=="},
       "d":true}
      """);
    HashSet<SubjectKeyRef> refs = [];

    ProtectedDocuments.CollectKeyReferences(stored, refs);

    await Assert.That(refs).IsEquivalentTo([new SubjectKeyRef(subject, "Health", "Care"), new SubjectKeyRef(subject, "Financial")]);
    await Assert.That(() => ProtectedDocuments.CollectKeyReferences(stored, null!)).Throws<ArgumentNullException>();
  }
}
