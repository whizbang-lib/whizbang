// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>Version 2 of a message with a name of its own.</summary>
[SchemaVersion("contracts-table/order", 2, Reason = "Several buyers")]
public sealed record OrderNamed([property: StreamId] Guid Id) : IEvent;

/// <summary>Version 3 of the same message, pointed at through the type before it.</summary>
[SchemaVersion(typeof(OrderNamed), 3, Reason = "Several currencies")]
public sealed record OrderNamedLater([property: StreamId] Guid Id) : IEvent;

/// <summary>#3372: which message a type is a version of, and which version, as generated code registers it.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/MessageContracts.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
[Category("MessageContracts")]
public class MessageContractsTests {
  private sealed class First;
  private sealed class Second;
  private sealed class Renamed;

  [Test]
  public async Task ADeclaredVersion_IsRegisteredWithItsMessageAsync() {
    await Assert.That(MessageContracts.Registered.Of(typeof(OrderNamed))).IsEqualTo(new MessageContract("contracts-table/order", 2));
    await Assert.That(MessageContracts.Registered.Of(typeof(OrderNamedLater))).IsEqualTo(new MessageContract("contracts-table/order", 3));
    await Assert.That(MessageContracts.Registered.TypesOf("contracts-table/order")).IsEquivalentTo([typeof(OrderNamedLater), typeof(OrderNamed)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("whoever looks a message up wants its newest type first");
  }

  [Test]
  public async Task TheVersionsItsMembersMake_CountTooAsync() {
    await Assert.That(MessageContracts.Registered.Of(typeof(BuyerRenamed))).IsEqualTo(new MessageContract("Whizbang.Core.Tests.Messaging.BuyerRenamed", 3));
  }

  [Test]
  public async Task VersionOneOfAMessageNamedAfterItsType_SaysNothingAsync() {
    // Nothing is stamped for it, so a message that never changed stays what it was on the wire.
    await Assert.That(MessageContracts.Registered.Of(typeof(CartForShipping))).IsNull().Because("it stands for another service's message, whose versions are not its own");
    await Assert.That(new MessageContracts().Of(typeof(First))).IsNull();
    await Assert.That(new MessageContracts().TypesOf("anything")).IsEmpty();
  }

  [Test]
  public async Task ARenamedMessagesKey_AndItsVersion_AreRegisteredInEitherOrderAsync() {
    // Two generators know one half each, and no order is promised between them.
    foreach (var isKeyFirst in new[] { true, false }) {
      var table = new MessageContracts();
      if (isKeyFirst) {
        table.RegisterKey(typeof(Renamed), "Shop.Cart");
      }
      table.Register(typeof(Renamed), 2);
      table.RegisterKey(typeof(Renamed), "Shop.Cart");

      await Assert.That(table.Of(typeof(Renamed))).IsEqualTo(new MessageContract("Shop.Cart", 2));
      await Assert.That(table.TypesOf("Shop.Cart")).IsEquivalentTo([typeof(Renamed)]);
    }
    var unchanged = new MessageContracts();
    unchanged.RegisterKey(typeof(Renamed), "Shop.Cart");
    await Assert.That(unchanged.Of(typeof(Renamed))).IsEqualTo(new MessageContract("Shop.Cart", 1));
  }

  [Test]
  public async Task TheSameTypeAgain_ReplacesWhatWasRegisteredAsync() {
    var table = new MessageContracts();
    table.Register(typeof(First), 2, "a");
    table.Register(typeof(First), 3, "b");
    table.Register(typeof(Second), 1, "b");

    await Assert.That(table.TypesOf("a")).IsEmpty();
    await Assert.That(table.TypesOf("b")).IsEquivalentTo([typeof(First), typeof(Second)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task WhatSaysNothing_IsRefusedAsync() {
    var table = new MessageContracts();
    await Assert.That(() => table.Register(null!, 2)).Throws<ArgumentNullException>();
    await Assert.That(() => table.Register(typeof(First), 0)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => table.RegisterKey(typeof(First), " ")).Throws<ArgumentException>();
    await Assert.That(() => table.TypesOf(null!)).Throws<ArgumentNullException>();
  }

  private sealed class Shipment : Whizbang.Core.Minting.CompositeEventBase;

  /// <summary>
  /// #3372: a composite written with its children says each child's version beside its own, by ordinal, and nothing more than
  /// its own when no child has anything to say.
  /// </summary>
  [Test]
  public async Task ACompositesStamp_CarriesEachChildsByOrdinal_BesideItsOwnAsync() {
    var table = new MessageContracts();
    table.Register(typeof(OrderNamed), 2, "orders/named");
    var named = new MessageContractStamp { Key = "orders/named", Version = 2 };
    var id = Guid.CreateVersion7();
    var shipment = new Shipment { Inner = [new ParcelSent(id, "1 Main St"), null!, new OrderNamed(id)] };

    await Assert.That(table.StampOf((object?)null)).IsNull();
    await Assert.That(table.StampOf(new OrderNamed(id))).IsEqualTo(named);
    await Assert.That(table.StampOf(new Shipment())).IsNull();
    await Assert.That(table.StampOf(new Shipment { Inner = [new ParcelSent(id, "1 Main St"), null!] })).IsNull()
      .Because("nothing is said of any child, nor of the composite");

    var ofAnUnversionedComposite = table.StampOf(shipment);
    await Assert.That(ofAnUnversionedComposite?.Key).IsNull();
    await Assert.That(ofAnUnversionedComposite?.Version).IsEqualTo(1).Because("a composite that says nothing of itself is at its first version");
    await Assert.That(ofAnUnversionedComposite!.Inner!.Count).IsEqualTo(3);
    await Assert.That(ofAnUnversionedComposite.Inner[0]).IsNull();
    await Assert.That(ofAnUnversionedComposite.Inner[1]).IsNull().Because("a child that is missing has nothing said of it, and keeps its place");
    await Assert.That(ofAnUnversionedComposite.Inner[2]).IsEqualTo(named);

    table.Register(typeof(Shipment), 4, "shipments");
    var ofAVersionedComposite = table.StampOf(shipment);
    await Assert.That(ofAVersionedComposite?.Key).IsEqualTo("shipments");
    await Assert.That(ofAVersionedComposite?.Version).IsEqualTo(4);
    await Assert.That(ofAVersionedComposite!.Inner![2]).IsEqualTo(named);
  }

  /// <summary>#3375: a message is a later one only when it says a version past this build's. One that says nothing is not.</summary>
  [Test]
  public async Task AMessageIsLaterThanThisBuilds_OnlyWhenItSaysAVersionPastItAsync() {
    var table = new MessageContracts();
    table.Register(typeof(First), 3);

    await Assert.That(table.IsLaterThanThisBuilds(typeof(First), new MessageContractStamp { Version = 4 })).IsTrue();
    await Assert.That(table.IsLaterThanThisBuilds(typeof(First), new MessageContractStamp { Version = 3 })).IsFalse();
    await Assert.That(table.IsLaterThanThisBuilds(typeof(First), null)).IsFalse().Because("a version that isn't known isn't taken for a later one");
    await Assert.That(table.IsLaterThanThisBuilds(typeof(Second), new MessageContractStamp { Version = 2 })).IsTrue()
      .Because("a type nothing was declared for is at version 1");
    await Assert.That(table.IsLaterThanThisBuilds(typeof(Second), new MessageContractStamp { Version = 1 })).IsFalse();
    await Assert.That(table.IsLaterThanThisBuilds(typeof(Second), null)).IsFalse();
  }

  private sealed class Catalog(params Type[] messages) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [.. messages.Select(static m => new MessageTypeCatalogEntry(m, m.Name, "event", null)),
      new(typeof(System.Text.StringBuilder), "Shop.ReadModel", "perspective", null)];
  }

  /// <summary>#3375: what two builds compare is every contract of every message, and it isn't known while one of them has no lock.</summary>
  [Test]
  public async Task TheFingerprint_CoversEveryAssemblyWithMessages_OrIsNotKnownAsync() {
    var contracts = new MessageContracts();
    var catalog = new Catalog(typeof(MessageContractsTests), typeof(MessageContracts));
    await Assert.That(contracts.FingerprintOf(null)).IsNull();
    await Assert.That(contracts.FingerprintOf(new Catalog())).IsNull().Because("a read model is no message");
    contracts.RegisterLocks(typeof(MessageContractsTests).Assembly, "a");
    await Assert.That(contracts.FingerprintOf(catalog)).IsNull().Because("the other assembly's messages could be anything");

    contracts.RegisterLocks(typeof(MessageContracts).Assembly, "b");
    var known = contracts.FingerprintOf(catalog);
    await Assert.That(known).IsNotNull();
    await Assert.That(contracts.FingerprintOf(new Catalog(typeof(MessageContracts), typeof(MessageContractsTests)))).IsEqualTo(known);
    contracts.RegisterLocks(typeof(MessageContracts).Assembly, "c");
    await Assert.That(contracts.FingerprintOf(catalog)).IsNotEqualTo(known);
  }
}
