// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Tests.Messaging;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>#3375: each service says which versions it reads, and a sender keeps the old names while one may still need them.</summary>
/// <docs>messaging/addressed-delivery#what-a-service-advertises</docs>
/// <code-under-test>src/Whizbang.Core/Addressing/ReaderVersions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Addressing/KeepSet.cs</code-under-test>
public class ReaderVersionsTests {
  private const string KEY = "Whizbang.Core.Tests.Messaging.BuyerRenamed";
  private static readonly KeyValuePair<Type, MessageContract>[] _sent = [KeyValuePair.Create(typeof(BuyerRenamed), new MessageContract(KEY, 3))];

  [Test]
  public async Task AKeepSet_SaysTheVersionItReads_OfWhatIsPastTheFirstAsync() {
    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(NullMessageTypeCatalog.Instance,
      new FixedConsumerRegistry(Wire<BuyerRenamed>(), Wire<AddressedOrderPlaced>()), new RuntimeRegistry(), null, null, new HashSet<string>(), []));

    await Assert.That(set.Types).IsEquivalentTo([Wire<BuyerRenamed>(), Wire<AddressedOrderPlaced>(), KEY + "@3"]);
    await Assert.That(set.Fingerprint).IsNotEqualTo(KeepSet.Create([Wire<BuyerRenamed>(), Wire<AddressedOrderPlaced>()], []).Fingerprint)
      .Because("the hash is what tells the other services to ask again");
  }

  [Test]
  public async Task AMessageKeptByItsNamespace_StillSaysItsVersionAsync() {
    using var meter = new System.Diagnostics.Metrics.Meter("reader-versions-absorbed");
    var consumed = new FixedConsumerRegistry(Wire<BuyerRenamed>());

    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(NullMessageTypeCatalog.Instance, consumed, new RuntimeRegistry(), null,
      Policy(consumed, meter, "whizbang.core.tests.messaging"), new HashSet<string>(["Whizbang.Core.Tests.Messaging"]), []));

    await Assert.That(set.Types).IsEquivalentTo([KEY + "@3"]);
  }

  [Test]
  public async Task AReader_IsBehind_UntilEveryInstanceOfItSaysThisVersionAsync() {
    var type = Wire<BuyerRenamed>();

    await Assert.That(_isBehind(type)).IsTrue().Because("saying nothing, it reads the first version as far as anyone knows");
    await Assert.That(_isBehind(type, KEY + "@2")).IsTrue();
    await Assert.That(_isBehind(type, KEY + "@2", KEY + "@3")).IsTrue().Because("a rolling deploy has both, and an instance on the old one still receives");
    await Assert.That(_isBehind(type, KEY + "@3")).IsFalse();
    await Assert.That(_isBehind(type, KEY + "@10")).IsFalse().Because("a reader ahead knows every earlier name");
  }

  [Test]
  public async Task AServiceThatDoesNotConsumeIt_HoldsNothingBackAsync() {
    await Assert.That(_isBehind(Wire<AddressedOrderPlaced>())).IsFalse();
    await Assert.That(ReaderVersions.IsAnyBehind([], _sent)).IsFalse();
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("audit", "h", Wire<AddressedOrderPlaced>()) with { Namespaces = ["whizbang.core.tests.messaging"] }], _sent)).IsTrue()
      .Because("it takes the whole namespace, and says no version");
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("old", "h", Wire<BuyerRenamed>()) with { Kind = ConsumerDirectoryKinds.AUTHORED }], _sent)).IsFalse()
      .Because("what it sends, it doesn't read");
  }

  [Test]
  public async Task AMessageKnownByItsKey_IsFoundUnderItAsync() {
    KeyValuePair<Type, MessageContract>[] sent = [KeyValuePair.Create(typeof(BuyerRenamed), new MessageContract("orders.buyer", 2))];

    await Assert.That(ReaderVersions.IsAnyBehind([Entry("s", "h", Wire<BuyerRenamed>(), "orders.buyer@2")], sent)).IsFalse();
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("s", "h", Wire<BuyerRenamed>(), KEY + "@2")], sent)).IsTrue();
  }

  /// <summary>Anything a directory can't say for certain counts as behind: nothing heard yet, still warming up, or turned off.</summary>
  [Test]
  public async Task ADirectory_KnowsOnlyOnceItIsSettledAsync() {
    var (directory, store, time) = Directory();
    await Assert.That(directory.MayAReaderBeBehind).IsTrue().Because("cold");

    _ = await store.RecordEntryAsync(Entry("billing", "h1", Wire<BuyerRenamed>(), KEY + "@3"), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);
    time.Advance(TimeSpan.FromMinutes(5));
    await Assert.That(directory.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(directory.MayAReaderBeBehind).IsFalse();

    _ = await store.RecordEntryAsync(Entry("shipping", "h2", Wire<BuyerRenamed>()), CancellationToken.None);
    await directory.ReloadAsync(CancellationToken.None);
    await Assert.That(directory.MayAReaderBeBehind).IsTrue();
  }

  /// <summary>
  /// A service that still lists a message under a name it had reads it there. A former name is whatever was stored, and one
  /// without a namespace is in no namespace a service takes whole.
  /// </summary>
  [Test]
  public async Task AReaderOfAFormerName_IsBehindToo_AndANameWithoutANamespaceIsInNoneAsync() {
    const string former = "Legacy.Sales.BuyerChanged, Legacy.Contracts";
    const string bare = "BuyerChanged, Legacy.Contracts";
    Whizbang.Core.Perspectives.RenamedMessageType[] renamed = [new(Wire<BuyerRenamed>(), [former, bare])];

    await Assert.That(ReaderVersions.IsAnyBehind([Entry("billing", "h", former)], _sent, renamed)).IsTrue();
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("billing", "h", bare)], _sent, renamed)).IsTrue();
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("billing", "h", former)], _sent)).IsFalse()
      .Because("nothing says that name is this message's");
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("billing", "h", former, KEY + "@3")], _sent, renamed)).IsFalse();
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("audit", "h") with { Namespaces = ["legacy.sales"] }], _sent, renamed)).IsTrue()
      .Because("it takes the former name's whole namespace");
    await Assert.That(ReaderVersions.IsAnyBehind([Entry("audit", "h") with { Namespaces = ["", "legacy.contracts"] }], _sent, renamed)).IsFalse()
      .Because("the name without a namespace is in none, and the others are in neither of these");
  }

  private static bool _isBehind(params string[] types) => ReaderVersions.IsAnyBehind([Entry("billing", "h", types)], _sent);
}
