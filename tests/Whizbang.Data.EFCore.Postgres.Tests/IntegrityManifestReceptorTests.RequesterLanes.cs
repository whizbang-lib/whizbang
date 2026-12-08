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
/// #2943: a re-check names the streams of its surplus rows, and the origin answers the digest buckets it holds under the
/// asker's lane for them: the exact record of what it holds as received from the asker where it no longer stores the
/// events (a stream archived there). The asker returns to its own lane the events those buckets prove, before it compares.
/// </summary>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
public partial class IntegrityManifestReceptorTests {
  private static RequestIntegrityManifest _recheckAsk(Guid? asker, System.Collections.Generic.IReadOnlyList<Guid>? streams) => new() {
    RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
    RequesterService = "auditor-svc",
    Topic = "inbox",
    EventTypes = ["Contracts.TypeX"],
    Level = ManifestLevel.Streams,
    Recheck = true,
    RequesterServiceId = asker,
    WrittenHereStreams = streams,
  };

  [Test]
  public async Task RequestReceptor_AskedAboutStreams_AnswersTheBucketsItHoldsUnderTheAskersLane_EvenWithNothingElseToSayAsync() {
    var asker = TrackedGuid.New().Value;
    var (split, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var coordinator = new AuditCoordinator();
    coordinator.RequesterLanes.Add(_digest(split, 31, 41, 25));
    coordinator.RequesterLanes.Add(_digest(TrackedGuid.New().Value, 32, 42, 3));   // a stream the ask did not name
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);

    await new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestRequestReceptor>.Instance).HandleAsync(_recheckAsk(asker, [split, other]));

    var answer = transport.Published.ConvertAll(p => _answerOf(p.Envelope)).Single();
    await Assert.That(answer.RequesterLaneDigests!.Select(d => d.StreamId)).IsEquivalentTo([split])
      .Because("the origin archived the stream, so it stores nothing to digest; its bucket under the asker's lane still says what it holds");
    await Assert.That(answer.ReceivedFromRequester).IsNull().Because("no candidate was named");
    await Assert.That(coordinator.LaneLookups.Single().Requester).IsEqualTo(asker);
  }

  [Test]
  public async Task RequestReceptor_NoBucketUnderTheAskersLane_OrNoAsker_AnswersNoneAsync() {
    var coordinator = new AuditCoordinator { OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2)] };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_recheckAsk(TrackedGuid.New().Value, [TrackedGuid.New().Value]));
    await receptor.HandleAsync(_recheckAsk(null, [TrackedGuid.New().Value]));
    await receptor.HandleAsync(_recheckAsk(TrackedGuid.New().Value, []));

    await Assert.That(transport.Published.ConvertAll(p => _answerOf(p.Envelope)).All(a => a.RequesterLaneDigests is null)).IsTrue();
    await Assert.That(coordinator.LaneLookups.Count).IsEqualTo(1)
      .Because("only an ask that names its asker and some streams is looked up");
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerCarryingBucketsUnderThisLane_ReturnsWhatTheyProve_UnderThisServicesNameAsync() {
    var coordinator = new AuditCoordinator();
    var bucket = _digest(TrackedGuid.New().Value, 31, 41, 25);
    var sp = _provider(coordinator, new CaptureTransport());
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, []) with {
      Level = ManifestLevel.Streams,
      ComputedThrough = null,
      Recheck = true,
      RequesterLaneDigests = [bucket],
    });

    var (origin, name, buckets) = coordinator.LaneRestores.Single();
    await Assert.That((origin, name)).IsEqualTo((coordinator.OriginId, "auditor-svc"))
      .Because("only rows under the origin that answered can move, and only those this service's own publish wrote");
    await Assert.That(buckets).IsEquivalentTo([bucket]);
  }

  [Test]
  public async Task ManifestReceptor_WithoutItsOwnName_ReturnsNothingByLaneAsync() {
    var coordinator = new AuditCoordinator();
    var sp = _provider(coordinator, new CaptureTransport(), withInstanceProvider: false);
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, []) with {
      Level = ManifestLevel.Streams,
      ComputedThrough = null,
      Recheck = true,
      RequesterLaneDigests = [_digest(TrackedGuid.New().Value, 31, 41, 25)],
    });

    await Assert.That(coordinator.LaneRestores).IsEmpty().Because("no first hop can name a service that does not know its own name");
  }
}
