// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>#2713: the fleet-state view: every instance's mode and last change, and the stragglers for a request.</summary>
[Category("OperatingMode")]
public class OperatingFleetStateTests {
  private static readonly Guid _request = Guid.Parse("33333333-3333-4333-8333-333333333333");
  private static readonly DateTimeOffset _t0 = DateTimeOffset.UnixEpoch;

  private static Guid _instance(int n) => Guid.Parse($"00000000-0000-4000-8000-00000000000{n}");

  private static OperatingModeChanged _changed(string service, int instance, string to, DateTimeOffset at, Guid? requestId = null, long sequence = 0) => new() {
    StreamId = OperatingModeEventStreams.For(service),
    Service = service,
    Instance = _instance(instance),
    OccurredAt = at,
    From = NORMAL,
    To = to,
    Source = requestId is null ? OperatingStateSource.Configuration : OperatingStateSource.Fleet,
    Reason = "r",
    Actor = "a",
    RequestId = requestId,
    FleetSequence = sequence,
    EffectiveCapabilities = [],
  };

  private static OperatingModeChangeRequested _requested(IReadOnlyList<string>? services = null) => new() {
    StreamId = OperatingModeEventStreams.For("billing"),
    Service = "billing",
    Instance = _instance(1),
    OccurredAt = _t0,
    RequestId = _request,
    TargetMode = ISOLATED,
    Actor = "a",
    Reason = "r",
    FleetSequence = 10,
    Services = services,
  };

  private static OperatingModeChangeRejected _rejected(string service, int instance) => new() {
    StreamId = OperatingModeEventStreams.For(service),
    Service = service,
    Instance = _instance(instance),
    OccurredAt = _t0,
    RequestId = _request,
    FleetSequence = 10,
    Kind = OperatingModeRejectionKind.Unauthorized,
    Reason = "no",
  };

  [Test]
  public async Task FleetState_ShowsEveryServiceInstance_AndStragglersForARequestAsync() {
    var store = new InMemoryOperatingFleetStore();
    var fleet = new OperatingFleetState(store);
    // Four instances report at start.
    foreach (var (service, n) in new[] { ("billing", 1), ("billing", 2), ("orders", 3), ("orders", 4) }) {
      await fleet.OnEventAsync(_changed(service, n, NORMAL, _t0), CancellationToken.None);
    }
    await fleet.OnEventAsync(_requested(), CancellationToken.None);
    // billing/1 applies it; orders rejects it (one instance answers for the service); billing/2 has not answered.
    await fleet.OnEventAsync(_changed("billing", 1, ISOLATED, _t0.AddMinutes(1), _request, 10), CancellationToken.None);
    await fleet.OnEventAsync(_rejected("orders", 3), CancellationToken.None);

    var snapshot = await fleet.GetAsync();
    await Assert.That(snapshot.Instances.Select(i => $"{i.Service}/{i.InstanceId.ToString()[^1]}:{i.Mode}")).IsEquivalentTo(
      ["billing/1:Isolated", "billing/2:Normal", "orders/3:Normal", "orders/4:Normal"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var billing1 = snapshot.Instances[0];
    await Assert.That(billing1.Since).IsEqualTo(_t0.AddMinutes(1));
    await Assert.That(billing1.Source).IsEqualTo(OperatingStateSource.Fleet);
    await Assert.That(billing1.LastRequestId).IsEqualTo(_request);
    await Assert.That(billing1.FleetSequence).IsEqualTo(10);

    var stragglers = await fleet.StragglersAsync(_request);
    await Assert.That(stragglers.Single().InstanceId).IsEqualTo(_instance(2));
  }

  [Test]
  public async Task Stragglers_RespectTheScope_AndANewerRequestApplied_AndAnUnknownRequestNamesEveryoneAsync() {
    var store = new InMemoryOperatingFleetStore();
    var fleet = new OperatingFleetState(store);
    await fleet.OnEventAsync(_changed("billing", 1, NORMAL, _t0), CancellationToken.None);
    await fleet.OnEventAsync(_changed("orders", 2, NORMAL, _t0), CancellationToken.None);
    await fleet.OnEventAsync(_changed("audit", 3, ISOLATED, _t0, Guid.NewGuid(), 99), CancellationToken.None);
    await fleet.OnEventAsync(_requested(["Billing", "audit"]), CancellationToken.None);

    var stragglers = await fleet.StragglersAsync(_request);
    // orders is out of scope; audit already applied a newer request.
    await Assert.That(stragglers.Single().Service).IsEqualTo("billing");

    var unknown = await fleet.StragglersAsync(Guid.NewGuid());
    await Assert.That(unknown).Count().IsEqualTo(3);
  }

  [Test]
  public async Task TheStore_KeepsTheNewestReport_TheSinceOfAnUnchangedMode_AndAnswersHeardBeforeTheirRequestAsync() {
    var store = new InMemoryOperatingFleetStore();
    await store.RecordAsync(_changed("billing", 1, ISOLATED, _t0.AddMinutes(5)), CancellationToken.None);
    // An older report never overwrites a newer one.
    await store.RecordAsync(_changed("billing", 1, NORMAL, _t0.AddMinutes(1)), CancellationToken.None);
    // A later report of the same mode keeps its since.
    await store.RecordAsync(_changed("billing", 1, ISOLATED, _t0.AddMinutes(9)), CancellationToken.None);
    var instance = (await store.ReadInstancesAsync(CancellationToken.None)).Single();
    await Assert.That(instance.Mode).IsEqualTo(ISOLATED);
    await Assert.That(instance.Since).IsEqualTo(_t0.AddMinutes(5));
    await Assert.That(instance.ReportedAt).IsEqualTo(_t0.AddMinutes(9));

    // An answer heard before its request is kept; the request heard later keeps it; an answer twice is kept once.
    await store.RecordAsync(_rejected("orders", 2), CancellationToken.None);
    await store.RecordAsync(_rejected("orders", 2), CancellationToken.None);
    var early = await store.ReadRequestAsync(_request, CancellationToken.None);
    await Assert.That(early!.Answers).Count().IsEqualTo(1);
    await store.RecordAsync(_requested(), CancellationToken.None);
    var request = await store.ReadRequestAsync(_request, CancellationToken.None);
    await Assert.That(request!.TargetMode).IsEqualTo(ISOLATED);
    await Assert.That(request.FleetSequence).IsEqualTo(10);
    await Assert.That(request.Answers.Single().Rejected).IsTrue();
    await Assert.That(await store.ReadRequestAsync(Guid.NewGuid(), CancellationToken.None)).IsNull();

    // A fence event changes nothing in the view.
    await store.RecordAsync(new EnvironmentRebound {
      StreamId = Guid.Empty,
      Service = "billing",
      Instance = Guid.Empty,
      OccurredAt = _t0,
      FromBinding = Guid.Empty,
      ToBinding = Guid.Empty,
      Actor = "a",
      Reason = "r",
    }, CancellationToken.None);
    await Assert.That(await store.ReadInstancesAsync(CancellationToken.None)).Count().IsEqualTo(1);
    await Assert.That(async () => await store.RecordAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingFleetState(null!)).Throws<ArgumentNullException>();
  }
}
