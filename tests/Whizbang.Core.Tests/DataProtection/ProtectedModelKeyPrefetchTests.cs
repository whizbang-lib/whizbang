// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The key prefetch every model a perspective runner folds goes through before anything serializes it, and the one a
/// reader of a stored document goes through before it deserializes it (#2918): each resolves, in one asynchronous call,
/// the keys the synchronous document converter would otherwise wait for.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocuments.cs</code-under-test>
public class ProtectedModelKeyPrefetchTests {
  internal sealed record Account(Guid AccountId, Guid? OwnerId, string? Balance, string? Diagnosis, string? Nickname);

  // Balance follows the service default under the account; Diagnosis is sealed under the owner; Nickname is plaintext.
  private static readonly ProtectedMember _balance = new("Balance", DataClass.Financial, null, 0);
  private static readonly ProtectedMember _diagnosis = new("Diagnosis", DataClass.Health, "Care", 1) { Storage = ProtectedStorage.Ciphertext };
  private static readonly ProtectedMember _nickname = new("Nickname", DataClass.PersonalData, null, 0) { Storage = ProtectedStorage.Plaintext };

  static ProtectedModelKeyPrefetchTests() {
    ProtectedTypes.RegisterDocument(typeof(Account),
      static p => [ProtectedTypes.SubjectIdOf(((Account)p).AccountId), ((Account)p).OwnerId], ["AccountId", "OwnerId"],
      [_balance, _diagnosis, _nickname]);
  }

  private static readonly JsonSerializerOptions _options = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver {
      Modifiers = {
        static info => {
          if (info.Type != typeof(Account)) {
            return;
          }
          foreach (var property in info.Properties) {
            var member = property.Name switch {
              "Balance" => _balance,
              "Diagnosis" => _diagnosis,
              "Nickname" => _nickname,
              _ => null,
            };
            if (member is not null) {
              property.Get = ProtectedDocuments.Owned(property.Get!);
              property.CustomConverter = new ProtectedDocumentFieldConverter<string?>(
                member, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string)));
            }
          }
        },
      },
    },
  };

  private static (ProtectedPayloadLeases Leases, FakeSubjectKeyStore Store) _leases(
      ProtectedStorage defaultStorage = ProtectedStorage.Ciphertext, FakeSubjectKeyStore? store = null) {
    store ??= new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    return (new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()) { DefaultProjectionStorage = defaultStorage }, store);
  }

  // An async method is a flow of its own: the leases it names are gone again when it returns to its caller.
  private static async Task<T> _inFlowAsync<T>(ProtectedPayloadLeases leases, Func<Task<T>> work) {
    ProtectedDocuments.Use(leases);
    return await work();
  }

  [Test]
  public async Task AModelsPrefetch_CreatesEveryKeyItsSealedMembersAreWrittenUnder_SoItsSaveAsksTheStoreNothingAsync() {
    var (leases, store) = _leases();
    var account = Guid.CreateVersion7();
    var owner = Guid.CreateVersion7();
    var model = new Account(account, owner, "10", "flu", "Dee");

    await leases.PrefetchModelKeysAsync(model);
    var asked = store.GetManyCalls + store.GetOrCreateManyCalls;
    var json = await _inFlowAsync(leases, () => Task.FromResult(JsonSerializer.Serialize(model, _options)));

    await Assert.That(asked).IsEqualTo(1).Because("one call resolves every key the model is written under");
    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(asked);
    await Assert.That(leases.BlockingFetches).IsEqualTo(0);
    await Assert.That(store.Held).IsEquivalentTo([
      new SubjectKeyRef(account, DataClass.Financial), new SubjectKeyRef(owner, DataClass.Health, "Care")])
      .Because("each member under its own subject; a plaintext member needs no key");
    await Assert.That(json).DoesNotContain("flu").And.Contains("Dee");
  }

  [Test]
  public async Task AModelsPrefetch_UnderAPlaintextDefault_OrWithAnUnsetSubject_ResolvesOnlyWhatIsSealedUnderAKnownSubjectAsync() {
    var (leases, store) = _leases(ProtectedStorage.Plaintext);
    var account = Guid.CreateVersion7();

    await leases.PrefetchModelKeysAsync(new Account(account, OwnerId: null, "10", "flu", "Dee"));

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(0)
      .Because("the balance follows the plaintext default, and the diagnosis's subject is not set: its write reports that");
  }

  [Test]
  public async Task AModelsPrefetch_OfKeysAlreadyCached_CompletesAtOnce_AndAsksNothingAsync() {
    var (leases, store) = _leases();
    var model = new Account(Guid.CreateVersion7(), Guid.CreateVersion7(), "10", "flu", null);
    await leases.PrefetchModelKeysAsync(model);
    var asked = store.GetManyCalls + store.GetOrCreateManyCalls;

    var again = leases.PrefetchModelKeysAsync(model);

    await Assert.That(again.IsCompletedSuccessfully).IsTrue().Because("a folded model's keys are cached after its first event");
    await again;
    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(asked);
  }

  [Test]
  public async Task AModelsPrefetch_OfNothingProtected_OrWithNoKeyStore_DoesNothingAsync() {
    var (leases, store) = _leases();
    var keyless = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());

    await leases.PrefetchModelKeysAsync(null);
    await leases.PrefetchModelKeysAsync("not a protected model");
    await keyless.PrefetchModelKeysAsync(new Account(Guid.CreateVersion7(), Guid.CreateVersion7(), "10", "flu", null));

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(0);
  }

  [Test]
  public async Task AStoredDocumentsPrefetch_CachesTheKeysItsSealedValuesName_SoItsReadAsksTheStoreNothingAsync() {
    var store = new FakeSubjectKeyStore();
    var (writer, _) = _leases(store: store);
    var model = new Account(Guid.CreateVersion7(), Guid.CreateVersion7(), "10", "flu", "Dee");
    await writer.PrefetchModelKeysAsync(model);
    var json = await _inFlowAsync(writer, () => Task.FromResult(JsonSerializer.Serialize(model, _options)));
    var (reader, _) = _leases(store: store);

    var (read, asked, after) = await _inFlowAsync(reader, async () => {
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(Account), json);
      var asked = store.GetManyCalls;
      var element = JsonElement.Parse(json);
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(Account), element);
      return (Model: JsonSerializer.Deserialize<Account>(json, _options), Asked: asked, After: store.GetManyCalls);
    });

    await Assert.That(read).IsEqualTo(model);
    await Assert.That(after).IsEqualTo(asked).Because("the keys were cached before the deserializer asked");
    await Assert.That(reader.BlockingFetches).IsEqualTo(0);
  }

  [Test]
  public async Task AStoredDocumentsPrefetch_OutsideTheFlow_OfAnotherType_OrNamingNoKey_DoesNothingAsync() {
    var (leases, store) = _leases();
    var stored = """{"AccountId":"0198f0b2-0000-7000-8000-000000000001","Balance":"plain"}""";

    await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(Account), stored);
    await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(Account), JsonElement.Parse(stored));
    await _inFlowAsync(leases, async () => {
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(string), stored);
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(string), JsonElement.Parse(stored));
      await ProtectedDocuments.PrefetchStoredKeysAsync(typeof(Account), stored);
      return 0;
    });

    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(0);
  }
}
