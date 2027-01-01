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
/// #2703: an origin answers every request it serves. A request for a type it does not own selects events it authored,
/// ships none of them (#2008), and used to send nothing at all, so the requester asked again until its repair budget was
/// spent and the rows then pinned the seal. Now the answer always ends with a bundle, and names the requested types this
/// origin does not serve.
/// </summary>
public partial class RedeliveryRequestReceptorTests {
  private const string ORDERS = "App.Contracts.Orders.Placed, App.Contracts";
  private const string SAGA = "App.Contracts.Sagas.StepTaken, App.Contracts";

  private static async Task<(SelectingCoordinator Coordinator, CaptureSerializer Serializer)> _askOwnerAsync(
      RequestRedeliveryCommand request, params RedeliveryEvent[] selection) {
    var coordinator = new SelectingCoordinator { Selection = selection };
    var serializer = new CaptureSerializer();
    await using var sp = _buildOwningProvider(coordinator, new CaptureTransport(), serializer, "orders-svc", ownedDomains: "App.Contracts.Orders");
    var receptor = new RedeliveryRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<RedeliveryRequestReceptor>.Instance);
    await receptor.HandleAsync(request);
    return (coordinator, serializer);
  }

  private static RequestRedeliveryCommand _typed(params string[] types) => new() {
    RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
    RequesterService = "damaged-svc",
    Topic = "inbox",
    EventTypes = types,
    FromCommitSequence = 3,
    ToCommitSequence = 30,
  };

  [Test]
  public async Task Receptor_ARequestForATypeItDoesNotOwn_IsAnsweredWithAnEmptyBundleNamingItNotServedAsync() {
    var (_, serializer) = await _askOwnerAsync(_typed(SAGA),
      _evt(_first, TrackedGuid.New().Value, 1) with { EventType = SAGA },
      _evt(_second, TrackedGuid.New().Value, 1) with { EventType = SAGA });

    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.InnerEventIds).IsEmpty().Because("events of a type it does not own are never shipped (#2008)");
    await Assert.That(bundle.NotServedEventTypes).IsEquivalentTo([SAGA])
      .Because("the requester learns no answer from this origin will ever bring that type");
    await Assert.That((bundle.AnswerContinues, bundle.AnswerBundleIndex, bundle.AnswerBundleCount, bundle.AnswersWholeType))
      .IsEqualTo((false, 0, (int?)1, true));
    await Assert.That((bundle.AnsweredFromCommitSequence, bundle.AnsweredToCommitSequence)).IsEqualTo(((long?)3, (long?)30))
      .Because("the empty answer covers the window the request asked for");
  }

  [Test]
  public async Task Receptor_ARequestForOwnedAndUnownedTypes_ShipsTheOwned_AndNamesTheRestOnTheLastBundleAsync() {
    var owned = TrackedGuid.New().Value;
    var (_, serializer) = await _askOwnerAsync(_typed(ORDERS, SAGA, SAGA),
      _evt(_first, owned, 1) with { EventType = ORDERS },
      _evt(_second, TrackedGuid.New().Value, 1) with { EventType = SAGA });

    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.InnerEventIds).IsEquivalentTo([owned]);
    await Assert.That(bundle.NotServedEventTypes).IsEquivalentTo([SAGA]).Because("each type is named once");
  }

  [Test]
  public async Task Receptor_ARequestForOwnedTypesOnly_NamesNothingNotServedAsync() {
    var (_, serializer) = await _askOwnerAsync(_typed(ORDERS));

    var bundle = serializer.Captured.Single().Payload;
    await Assert.That(bundle.InnerEventIds).IsEmpty().Because("nothing selected is still an answer");
    await Assert.That(bundle.NotServedEventTypes).IsNull();
  }
}
