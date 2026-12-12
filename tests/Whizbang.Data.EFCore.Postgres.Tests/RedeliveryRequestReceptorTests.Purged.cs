// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3052: an answer names, on its last bundle, the requested streams it reached none of that this origin purged, so the
/// requester records them as lost instead of asking again. Only unreached streams are asked about; a read that fails
/// names none and the answer still ends.
/// </summary>
public partial class RedeliveryRequestReceptorTests {
  private static RequestRedeliveryCommand _streams(params Guid[] streams) => _typed(ORDERS) with { StreamIds = streams };

  private static async Task<(SelectingCoordinator Coordinator, CaptureSerializer Serializer)> _askOwnerAsync(
      SelectingCoordinator coordinator, RequestRedeliveryCommand request) {
    var serializer = new CaptureSerializer();
    await using var sp = _buildOwningProvider(coordinator, new CaptureTransport(), serializer, "orders-svc", ownedDomains: "App.Contracts.Orders");
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);
    await receptor.HandleAsync(request);
    return (coordinator, serializer);
  }

  [Test]
  public async Task Receptor_ARequestNamingAStreamItPurged_NamesItOnTheLastBundle_AskingOnlyOfTheUnreachedAsync() {
    var (live, purged, missing) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var shipped = TrackedGuid.New().Value;
    var coordinator = new SelectingCoordinator {
      HonorStreams = true,
      Selection = [_evt(live, shipped, 1) with { EventType = ORDERS }],
      Purged = [purged],
    };

    var (_, serializer) = await _askOwnerAsync(coordinator, _streams(live, purged, missing));

    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.InnerEventIds).IsEquivalentTo([shipped]);
    await Assert.That(bundle.PurgedStreamIds).IsEquivalentTo([purged])
      .Because("the requester learns no answer from this origin will bring that stream; a stream nothing purged is not named");
    await Assert.That(coordinator.PurgedAsks.Single()).IsEquivalentTo([purged, missing])
      .Because("only the streams the answer reached none of are asked about");
  }

  [Test]
  public async Task Receptor_AnAnswerThatReachedEveryNamedStream_OrNamedNone_AsksNothingAboutPurgesAsync() {
    var live = TrackedGuid.New().Value;
    var coordinator = new SelectingCoordinator { HonorStreams = true, Selection = [_evt(live, TrackedGuid.New().Value, 1) with { EventType = ORDERS }] };

    var (_, reached) = await _askOwnerAsync(coordinator, _streams(live));
    var (_, whole) = await _askOwnerAsync(coordinator, _typed(ORDERS));

    await Assert.That(coordinator.PurgedAsks).IsEmpty();
    await Assert.That(reached.Captured.Single().Payload.PurgedStreamIds).IsNull();
    await Assert.That(whole.Captured.Single().Payload.PurgedStreamIds).IsNull();
  }

  [Test]
  public async Task Receptor_APurgeReadThatFails_NamesNone_AndTheAnswerStillEnds_WhileCancellationPropagatesAsync() {
    var purged = TrackedGuid.New().Value;
    var failing = new SelectingCoordinator { HonorStreams = true, Purged = [purged], PurgedFailure = new InvalidOperationException("store unavailable") };

    var (_, serializer) = await _askOwnerAsync(failing, _streams(purged));

    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.PurgedStreamIds).IsNull().Because("the requester asks again, as before");
    await Assert.That(bundle.AnswerBundleCount).IsEqualTo(1).Because("the answer still ends");

    var canceled = new SelectingCoordinator { HonorStreams = true, Purged = [purged], PurgedFailure = new OperationCanceledException() };
    await Assert.That(async () => await _askOwnerAsync(canceled, _streams(purged))).Throws<OperationCanceledException>();
  }
}
