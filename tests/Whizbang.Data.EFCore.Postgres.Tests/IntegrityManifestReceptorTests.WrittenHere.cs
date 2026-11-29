// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2657: both halves of an origin's proof that events were written by the asker. The origin, asked about the asker's
/// surplus candidates, names those it holds as received from the asker on its answer; the asker returns exactly those to
/// its local lane before it compares. Nothing moves on an answer that names nothing, and an older origin names nothing.
/// </summary>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
public partial class IntegrityManifestReceptorTests {

  [Test]
  public async Task RequestReceptor_AskedAboutCandidates_NamesThoseItHoldsAsReceivedFromTheAsker_OnEveryChunkAsync() {
    var coordinator = new AuditCoordinator();
    var asker = TrackedGuid.New().Value;
    var held = TrackedGuid.New().Value;
    var notHeld = TrackedGuid.New().Value;
    coordinator.HeldAsReceived[(asker, held)] = true;
    coordinator.OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2), _digest(TrackedGuid.New().Value, 12, 22, 1)];
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxDigestsPerManifest = 1 });
    var receptor = new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestIntegrityManifest {
      RuleFingerprint = IntegrityPairGuard.Fallback.Stamp(null),
      RequesterService = "auditor-svc",
      Topic = "inbox",
      EventTypes = ["Contracts.TypeX"],
      Level = ManifestLevel.Streams,
      RequesterServiceId = asker,
      WrittenHereCandidates = [held, notHeld],
    });

    var answers = transport.Published.ConvertAll(p => _answerOf(p.Envelope));
    await Assert.That(answers.Count).IsEqualTo(2).Because("precondition: two chunks");
    await Assert.That(answers.All(a => a.ReceivedFromRequester is [var only] && only == held)).IsTrue()
      .Because("only an event held as received from the asker proves the asker wrote it, and any chunk may be the one compared");
    await Assert.That(coordinator.HeldLookups.Single().Requester).IsEqualTo(asker);
  }

  [Test]
  public async Task RequestReceptor_ManyCandidates_LooksUpNoMoreThanTheBoundAsync() {
    var coordinator = new AuditCoordinator { OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2)] };
    var sp = _provider(coordinator, new CaptureTransport());
    var receptor = new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestIntegrityManifest {
      RuleFingerprint = IntegrityPairGuard.Fallback.Stamp(null),
      RequesterService = "auditor-svc",
      Topic = "inbox",
      EventTypes = ["Contracts.TypeX"],
      Level = ManifestLevel.Streams,
      RequesterServiceId = TrackedGuid.New().Value,
      WrittenHereCandidates = [.. Enumerable.Range(0, RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES + 10).Select(_ => TrackedGuid.New().Value)],
    });

    await Assert.That(coordinator.HeldLookups.Single().Count).IsEqualTo(RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES)
      .Because("one request never grows the origin's lookup past the bound");
  }

  [Test]
  [Arguments(true, false)]
  [Arguments(false, true)]
  [Arguments(true, true)]
  public async Task RequestReceptor_WithoutTheAskersId_OrCandidates_OrAnyHeld_NamesNothingAsync(bool withId, bool withCandidates) {
    var coordinator = new AuditCoordinator { OwnDigests = [_digest(TrackedGuid.New().Value, 11, 21, 2)] };
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);
    var receptor = new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(new RequestIntegrityManifest {
      RuleFingerprint = IntegrityPairGuard.Fallback.Stamp(null),
      RequesterService = "auditor-svc",
      Topic = "inbox",
      EventTypes = ["Contracts.TypeX"],
      Level = ManifestLevel.Streams,
      RequesterServiceId = withId ? TrackedGuid.New().Value : null,
      WrittenHereCandidates = withCandidates ? [TrackedGuid.New().Value] : [],
    });

    await Assert.That(_answerOf(transport.Published.Single().Envelope).ReceivedFromRequester).IsNull()
      .Because("an answer names an event only when the asker named it, said who it is, and this store holds it so");
    await Assert.That(coordinator.HeldLookups.Count).IsEqualTo(withId && withCandidates ? 1 : 0)
      .Because("a request that cannot be answered so looks nothing up");
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerThatNamesEventsHeldAsReceivedFromHere_ReturnsThemToTheLocalLaneAsync() {
    var coordinator = new AuditCoordinator();
    var stream = TrackedGuid.New().Value;
    var proven = TrackedGuid.New().Value;
    var sp = _provider(coordinator, new CaptureTransport());
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(stream, 11, 21, 2)]) with { ReceivedFromRequester = [proven] });

    var (restoredFrom, ids) = coordinator.ProvenRestores.Single();
    await Assert.That(restoredFrom).IsEqualTo(coordinator.OriginId).Because("only rows stored under the origin that answered can move");
    await Assert.That(ids).IsEquivalentTo([proven]);
  }

  [Test]
  public async Task ManifestReceptor_AnAnswerThatNamesNothing_MovesNothingAsync() {
    var coordinator = new AuditCoordinator();
    var sp = _provider(coordinator, new CaptureTransport());
    var receptor = new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance);

    await receptor.HandleAsync(_manifest(coordinator, [_digest(TrackedGuid.New().Value, 11, 21, 2)]) with { ReceivedFromRequester = [] });
    await receptor.HandleAsync(_manifest(coordinator, [_digest(TrackedGuid.New().Value, 11, 21, 2)]));

    await Assert.That(coordinator.ProvenRestores).IsEmpty().Because("nothing moves without the origin naming it");
  }

  private static IntegrityManifest _answerOf(IMessageEnvelope envelope) =>
    (IntegrityManifest)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(),
      JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(IntegrityManifest)))!;
}
