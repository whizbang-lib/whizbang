// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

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
