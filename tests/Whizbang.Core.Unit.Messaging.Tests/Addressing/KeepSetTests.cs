// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: what an instance advertises is the receive gate's keep set, enumerated by one function (C1), and its
/// stored form is normalized, so instances of one release share one fingerprint.
/// </summary>
public class KeepSetTests {
  [Test]
  public async Task Create_NormalizesDeduplicatesAndSorts_SoTheFingerprintIsTheSetsAsync() {
    var a = KeepSet.Create(
      ["B.Type, B", "A.Type, A, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "B.Type, B", " "],
      ["Orders.Contracts", "orders.contracts", ""]);
    var b = KeepSet.Create(["A.Type, A", "B.Type, B"], ["orders.contracts"]);

    await Assert.That(a.Types).IsEquivalentTo(["A.Type, A", "B.Type, B"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(a.Namespaces).IsEquivalentTo(["orders.contracts"]);
    await Assert.That(a.Fingerprint).IsEqualTo(b.Fingerprint);
    await Assert.That(a.Fingerprint.Length).IsEqualTo(32);
    await Assert.That(KeepSet.Create(["A.Type, A"], []).Fingerprint).IsNotEqualTo(a.Fingerprint);
    // A type and a namespace of the same spelling are different sets.
    await Assert.That(KeepSet.Create(["x"], []).Fingerprint).IsNotEqualTo(KeepSet.Create([], ["x"]).Fingerprint);
    await Assert.That(KeepSet.Empty.Types).IsEmpty();
    await Assert.That(KeepSet.Empty.Namespaces).IsEmpty();
  }

  [Test]
  public async Task Create_RequiresItsListsAsync() {
    await Assert.That(() => KeepSet.Create(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => KeepSet.Create([], null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task KeepSet_EveryCatalogType_AdvertisedIffTheGateKeepsItAsync() {
    // C1: every source the receive gate keeps by, and a type it does not keep. The advertised set equals the gate's
    // answer over the whole catalog, in both directions, with two documented differences: a type in an absorbed
    // namespace is advertised by its namespace, and a runtime event subscription is advertised before any receptor
    // for it registers (over-delivery, never loss).
    using var meter = new Meter("keep-set-c1");
    var consumed = new FixedConsumerRegistry(Wire<AddressedOrderPlaced>());
    var runtime = new RuntimeRegistry();
    runtime.Add(typeof(AddressedOrderShipped));
    var catalog = new Catalog(typeof(AddressedOrderPlaced), typeof(AddressedOrderShipped), typeof(AddressedOrderAudited),
      typeof(KeepSetAbsorbed.AbsorbedHappened));
    var policy = Policy(consumed, meter, "whizbang.core.tests.addressing.keepsetabsorbed");
    var markers = new EventMarkerResolver(catalog);

    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(catalog, consumed, runtime, markers, policy,
      new HashSet<string>(["Whizbang.Core.Tests.Addressing.KeepSetAbsorbed"], StringComparer.OrdinalIgnoreCase), []));

    foreach (var entry in catalog.GetAll()) {
      var name = entry.ClrTypeName;
      var gateKeeps = ReceiveConsumerGate.Keeps(name, consumed, runtime, markers, policy);
      var byNamespace = set.Namespaces.Contains(TypeNameFormatter.GetPayloadNamespace(name)!.ToLowerInvariant());
      await Assert.That(set.Types.Contains(name) || byNamespace).IsEqualTo(gateKeeps).Because(name);
    }
    await Assert.That(set.Types).IsEquivalentTo([Wire<AddressedOrderPlaced>(), Wire<AddressedOrderShipped>()]);
    await Assert.That(set.Namespaces).IsEquivalentTo(["whizbang.core.tests.addressing.keepsetabsorbed"]);
  }

  [Test]
  public async Task Enumerate_ARuntimeEventSubscription_IsAdvertisedBeforeItsReceptorRegistersAsync() {
    using var meter = new Meter("keep-set-runtime-subscription");
    var nothing = new FixedConsumerRegistry();
    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(NullMessageTypeCatalog.Instance, nothing, new RuntimeRegistry(),
      null, null, new HashSet<string>(), [typeof(AddressedOrderAudited)]));

    await Assert.That(set.Types).IsEquivalentTo([Wire<AddressedOrderAudited>()]);
  }

  [Test]
  public async Task Enumerate_FrameworkTypes_AreNeverAdvertised_TheyAreAlwaysBroadcastAsync() {
    var framework = TypeNameFormatter.Format(typeof(ConsumerDirectoryAdvertisement));
    var registry = new FixedConsumerRegistry(framework, Wire<AddressedOrderPlaced>());
    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(NullMessageTypeCatalog.Instance, registry, new RuntimeRegistry(),
      null, null, new HashSet<string>(), []));

    await Assert.That(set.Types).IsEquivalentTo([Wire<AddressedOrderPlaced>()]);
  }

  [Test]
  public async Task Enumerate_ARegistryThatCannotListAndNoPolicy_AdvertisesWhatTheOtherSourcesKeepAsync() {
    var runtime = new RuntimeRegistry();
    runtime.Add(typeof(AddressedOrderShipped));
    var set = KeepSetEnumerator.Enumerate(new KeepSetSources(new Catalog(typeof(AddressedOrderShipped), typeof(AddressedOrderAudited)),
      null, runtime, null, null, new HashSet<string>(), []));

    await Assert.That(set.Types).IsEquivalentTo([Wire<AddressedOrderShipped>()]);
    await Assert.That(() => KeepSetEnumerator.Enumerate(null!)).Throws<ArgumentNullException>();
  }
}
