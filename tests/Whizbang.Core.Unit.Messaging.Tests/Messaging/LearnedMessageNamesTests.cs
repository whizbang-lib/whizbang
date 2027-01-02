// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A message named after its type, as most are.</summary>
public sealed record ParcelSent([property: StreamId] Guid Id, string Address) : IEvent;

/// <summary>A message with a key of its own.</summary>
public sealed record ParcelLost([property: StreamId] Guid Id) : IEvent;

/// <summary>
/// A message another service renamed is read as the type this one has for its key (#3375). Each test learns names of its own,
/// since the process has one table.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/LearnedMessageNames.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StoredTypeResolver.cs</code-under-test>
public class LearnedMessageNamesTests {
  private const string LOST_KEY = "parcels/lost";
  private static readonly string _sent = TypeNameFormatter.Format(typeof(ParcelSent));
  private static readonly string _lost = TypeNameFormatter.Format(typeof(ParcelLost));

  [Before(Class)]
  public static void DeclareTheKey() => MessageContracts.Registered.RegisterKey(typeof(ParcelLost), LOST_KEY);

  private static string _newName() => $"Shop.Parcels.Renamed{Guid.CreateVersion7():N}, Shop.Contracts";
  private static MessageContractStamp _key(string key) => new() { Key = key, Version = 1 };
  private static MessageContractStamp _keyOfSent() => _key(TypeNameFormatter.GetFullName(_sent));

  [Test]
  public async Task ANameNothingHereKnows_IsReadAsTheTypeOfItsKeyAsync() {
    var (sentNow, lostNow) = (_newName(), _newName());
    await Assert.That(StoredTypeResolver.TryResolve(sentNow, out _)).IsFalse();

    await Assert.That(LearnedMessageNames.Registered.Learn(sentNow, _keyOfSent())).IsTrue();
    await Assert.That(LearnedMessageNames.Registered.Learn(lostNow + ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", _key(LOST_KEY))).IsTrue();

    foreach (var (name, type) in new[] { (sentNow, typeof(ParcelSent)), (lostNow, typeof(ParcelLost)) }) {
      await Assert.That(StoredTypeResolver.TryResolve(name, out var resolved)).IsTrue();
      await Assert.That(resolved).IsEqualTo(type);
      await Assert.That(StoredTypeResolver.TryGetCurrentName(name, out var current)).IsTrue().Because("it is one more former name, to everything that asks for those");
      await Assert.That(current).IsEqualTo(TypeNameFormatter.Format(type));
    }
    await Assert.That(LearnedMessageNames.Registered.Learn(sentNow, _keyOfSent())).IsFalse().Because("it is known by now");
  }

  [Test]
  public async Task ItsPayloadAndItsEnvelope_AreReadAsThoseOfTheTypeAsync() {
    var name = _newName();
    var options = JsonContextRegistry.CreateCombinedOptions();
    _ = LearnedMessageNames.Registered.Learn(name, _keyOfSent());

    var payload = JsonSerializer.Deserialize("""{"Id": "0192d07e-0000-7000-8000-000000000001", "Address": "1 Main St"}""", StoredTypeResolver.TypeInfoOf(name, options)!);

    await Assert.That((payload as ParcelSent)?.Address).IsEqualTo("1 Main St");
    await Assert.That(StoredTypeResolver.TypeInfoOf(EnvelopeTypeNameHelper.Format(name), options)?.Type).IsEqualTo(typeof(MessageEnvelope<ParcelSent>));
  }

  [Test]
  public async Task NoName_IsNoMessages_OnceNamesAreLearnedAsync() {
    _ = LearnedMessageNames.Registered.Learn(_newName(), _keyOfSent());

    await Assert.That(StoredTypeResolver.TryResolve(null!, out _)).IsFalse();
    await Assert.That(StoredTypeResolver.TryResolve("", out _)).IsFalse();
    await Assert.That(LearnedMessageNames.Registered.Find(null!)).IsNull();
  }

  [Test]
  public async Task ANameIsNotLearned_WhenItSaysNothingUsefulAsync() {
    var name = _newName();
    var learned = LearnedMessageNames.Registered;

    await Assert.That(learned.Learn(name, null)).IsFalse().Because("a sender before keys says nothing");
    await Assert.That(learned.Learn(name, new() { Version = 2 })).IsFalse().Because("without a key, the key is the name itself");
    await Assert.That(learned.Learn(name, _key("parcels/unheard-of"))).IsFalse();
    await Assert.That(learned.Learn("", _keyOfSent())).IsFalse();
    await Assert.That(StoredTypeResolver.TryResolve(name, out _)).IsFalse();
  }

  /// <summary>A message with a key of its own is that key's, and not its type name's: a sender that says the name says another message.</summary>
  [Test]
  public async Task ATypesOwnName_IsNotTheKeyOfAMessageThatHasOneAsync() {
    var name = _newName();

    await Assert.That(LearnedMessageNames.Registered.Learn(name, _key(TypeNameFormatter.GetFullName(_lost)))).IsFalse();

    await Assert.That(StoredTypeResolver.TryResolve(name, out _)).IsFalse();
    await Assert.That(LearnedMessageNames.IsAnothersName(_sent, _key(TypeNameFormatter.GetFullName(_lost)))).IsFalse()
      .Because("no message here has that key, so nothing says whose name it is");
    await Assert.That(LearnedMessageNames.Registered.Learn(name, _key(LOST_KEY))).IsTrue().Because("under its key it is learned");
  }

  /// <summary>What a name already means is this build's to say, not a sender's.</summary>
  [Test]
  public async Task AKnownName_KeepsItsTypeAsync() {
    await Assert.That(LearnedMessageNames.Registered.Learn(_lost, _keyOfSent())).IsFalse();

    await Assert.That(StoredTypeResolver.TryResolve(_lost, out var type)).IsTrue();
    await Assert.That(type).IsEqualTo(typeof(ParcelLost));
  }

  [Test]
  public async Task AKnownNameWithAnothersKey_IsToldApartAsync() {
    await Assert.That(LearnedMessageNames.IsAnothersName(_lost, _keyOfSent())).IsTrue().Because("the two swapped names where it was sent");
    await Assert.That(LearnedMessageNames.IsAnothersName(_sent, _key(LOST_KEY))).IsTrue();

    await Assert.That(LearnedMessageNames.IsAnothersName(_lost, _key(LOST_KEY))).IsFalse();
    await Assert.That(LearnedMessageNames.IsAnothersName(_sent, _keyOfSent())).IsFalse();
    await Assert.That(LearnedMessageNames.IsAnothersName(_lost, _key("parcels/lost-since"))).IsFalse()
      .Because("a later build may have given the message a key, and nothing here has it");
    await Assert.That(LearnedMessageNames.IsAnothersName(_lost, null)).IsFalse();
    await Assert.That(LearnedMessageNames.IsAnothersName(_lost, new() { Version = 2 })).IsFalse();
    await Assert.That(LearnedMessageNames.IsAnothersName(_newName(), _keyOfSent())).IsFalse().Because("that is a name to learn");
  }

  /// <summary>Two types can be versions of one message. The one made for the version that was sent reads it, or else the latest.</summary>
  [Test]
  public async Task OfSeveralVersions_TheOneThatWasSentReadsIt_OrTheLatestAsync() {
    var key = $"parcels/{Guid.CreateVersion7():N}";
    MessageContracts.Registered.Register(typeof(ParcelWeighedOnce), 1, key);
    MessageContracts.Registered.Register(typeof(ParcelWeighed), 2, key);
    var (first, later) = (_newName(), _newName());

    _ = LearnedMessageNames.Registered.Learn(first, new() { Key = key, Version = 1 });
    _ = LearnedMessageNames.Registered.Learn(later, new() { Key = key, Version = 5 });

    await Assert.That(StoredTypeResolver.TryResolve(first, out var type) ? type : null).IsEqualTo(typeof(ParcelWeighedOnce));
    await Assert.That(StoredTypeResolver.TryResolve(later, out type) ? type : null).IsEqualTo(typeof(ParcelWeighed));
  }

  private sealed record ParcelWeighedOnce;
  private sealed record ParcelWeighed;

  /// <summary>
  /// A message this service has no type for, only ones that represent it, is known here by the name they declare. Under the name
  /// its sender gave it since, the same types read it.
  /// </summary>
  [Test]
  public async Task ARenamedMessageThatIsOnlyRepresented_IsReadAsTheTypesThatRepresentItAsync() {
    var name = _newName();
    var options = JsonContextRegistry.CreateCombinedOptions();
    var id = Guid.CreateVersion7();
    await Assert.That(StoredTypeResolver.StandInsOf(name)).IsEmpty();

    await Assert.That(LearnedMessageNames.Registered.Learn(name, _key("Elsewhere.Sales.CartCreated"))).IsTrue();

    await Assert.That(StoredTypeResolver.StandInsOf(name).Select(standIn => standIn.Type)).IsEquivalentTo([typeof(CartForShipping), typeof(AnyCartForShipping)]);
    await Assert.That(StoredTypeResolver.IsRepresentedAsEvent(name)).IsTrue();
    await Assert.That(StoredTypeResolver.TryResolve(name, out _)).IsFalse().Because("it still has no type of its own");
    await Assert.That(StoredTypeResolver.TypeInfoOf(EnvelopeTypeNameHelper.Format(name), options)?.Type).IsEqualTo(typeof(MessageEnvelope<JsonElement>));
    await Assert.That(new JsonLifecycleMessageDeserializer(options).DeserializeFromJsonElement(JsonElement.Parse($$"""{ "Id": "{{id}}", "Coupon": "TEN" }"""), name))
      .IsEqualTo(new CartForShipping(id) { Coupon = "TEN" });
    foreach (var type in new[] { typeof(CartForShipping), typeof(AnyCartForShipping) }) {
      await Assert.That(RenamedTypeAssociations.From(catalog: null).Single(renamed => renamed.CurrentName == TypeNameFormatter.Format(type)).FormerNames).Contains(name);
    }
  }

  /// <summary>It is kept under the name the types declare, and a start reads it back as theirs.</summary>
  [Test]
  public async Task ALearnedNameOfARepresentedMessage_IsKept_AndReadBackAsync() {
    var name = _newName();
    _ = LearnedMessageNames.Registered.Learn(name, _key("Elsewhere.Sales.CartCreated"));

    var kept = LearnedMessageNames.Registered.Find(name);
    await Assert.That(kept).IsEqualTo(new LearnedMessageName(name, "Elsewhere.Sales.CartCreated", "Elsewhere.Sales.CartCreated, Elsewhere.Contracts"));
    var afterAStart = new LearnedMessageNames();
    await Assert.That(afterAStart.Learn(kept!)).IsTrue();
    await Assert.That(afterAStart.RepresentedNameOf(name)).IsEqualTo("Elsewhere.Sales.CartCreated, Elsewhere.Contracts");
  }

  /// <summary>A name this service already represents a message under is that message's.</summary>
  [Test]
  public async Task ARepresentedName_IsNotLearnedForAnotherMessageAsync() {
    await Assert.That(LearnedMessageNames.Registered.Learn("Elsewhere.Sales.Counted, Elsewhere.Contracts", _key("Elsewhere.Sales.CartCreated"))).IsFalse();
  }

  [Test]
  [NotInParallel("LearnedNamesLimit")]
  public async Task ThereIsALimit_AndReachingItIsSaidAndCountedAsync() {
    var refused = 0L;
    using var listener = new System.Diagnostics.Metrics.MeterListener {
      InstrumentPublished = static (instrument, listener) => {
        if (instrument.Name == LearnedMessageNames.REFUSED) {
          listener.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, count, _, _) => Interlocked.Add(ref refused, count));
    listener.Start();
    var learned = new LearnedMessageNames();
    for (var i = 0; i < LearnedMessageNames.LIMIT; i++) {
      await Assert.That(learned.Learn($"Shop.Flood{i}, Shop", _keyOfSent())).IsTrue();
    }

    await Assert.That(learned.TakeIsFull()).IsTrue();
    await Assert.That(learned.TakeIsFull()).IsFalse().Because("it is said once");
    await Assert.That(learned.Learn("Shop.Flood0, Shop", _keyOfSent())).IsFalse().Because("that one is known");
    await Assert.That(refused).IsEqualTo(0L);
    await Assert.That(learned.Learn("Shop.OneMore, Shop", _keyOfSent())).IsFalse();
    await Assert.That(refused).IsEqualTo(1L);
    await Assert.That(learned.GetAll().Count).IsEqualTo(LearnedMessageNames.LIMIT);
    await Assert.That(learned.TryGet("Shop.Flood0, Shop", out _)).IsTrue();
  }

  /// <summary>Associations, subscriptions, the keep set and rebuilds all take a type's former names from here.</summary>
  [Test]
  public async Task ALearnedName_IsOneOfItsTypesFormerNamesAsync() {
    var name = _newName();
    _ = LearnedMessageNames.Registered.Learn(name, _keyOfSent());

    await Assert.That(RenamedTypeAssociations.From(catalog: null).Single(type => type.CurrentName == _sent).FormerNames).Contains(name);
  }
}
