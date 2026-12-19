// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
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
/// #3215: an origin's answer to a manifest ask never exceeds the transport's message size limit. Before it, a type-level
/// answer carried every stream start the ask asked about and every uncarried cut floor in one message; on Azure Service
/// Bus (256 KiB) such an answer was refused, the integrity delivery drain retried it five times and dropped it, and the
/// pair's stream starts were never answered.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
public partial class IntegrityManifestReceptorTests {
  /// <summary>Azure Service Bus's standard-tier limit, as its transport reports it.</summary>
  private const long SERVICE_BUS_LIMIT = 256L * 1024;

  [Test]
  public async Task RequestReceptor_AnAnswerOverTheTransportLimit_IsSentInPartsThatEachFit_AndAnswersEveryStartAsync() {
    var questions = Enumerable.Range(0, RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS).Select(_ => TrackedGuid.New().Value).ToList();
    var requestId = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      StreamStartAnswers = [.. questions.Select((q, i) => new StreamStartAnswer(q, 1_000_000 + i, i % 2 == 0 ? 999_999 + i : null))],
      CutFloors = [.. Enumerable.Range(0, 3_000).Select(i => new StreamCutFloor(TrackedGuid.New().Value, 1_000 + i, 5_000_000 + i))],
      WindowedTypeResult = new WindowedDigestResult {
        Digests = [.. Enumerable.Range(0, 100).Select(i => _typeDigest($"Contracts.Orders.Events.TypeNumber{i}", i, i + 1, i + 2))],
        ComputedThrough = 900,
      },
    };
    var transport = new CaptureTransport { MaxMessageSizeBytes = SERVICE_BUS_LIMIT };
    var sp = _provider(coordinator, transport, new StreamIntegrityOptions { MaxAuditWindowSequences = 1_000 });
    var receptor = new IntegrityManifestRequestReceptor(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_windowedAsk(since: 0) with { StreamStartQuestions = questions, RequestId = requestId });

    var answers = transport.Published.ConvertAll(p => _deserializeManifest(p.Envelope));
    await Assert.That(transport.Published.Max(p => CaptureTransport.WireSize(p.Envelope))).IsLessThanOrEqualTo(SERVICE_BUS_LIMIT)
      .Because("every part of the answer is measured serialized against the transport's limit before it is sent");
    await Assert.That(answers.TrueForAll(a => a.RequestId == requestId)).IsTrue()
      .Because("every part answers the same ask, so the asker settles each part's starts against it");
    var digestAnswer = answers.Single(a => a.ComputedThrough is not null);
    await Assert.That(digestAnswer.ChunkCount).IsEqualTo(1)
      .Because("a type-level window seals only from an answer that arrives whole, in one chunk");
    await Assert.That(digestAnswer.Digests.Count).IsEqualTo(100);
    await Assert.That(digestAnswer.CutFloors).IsNotNull()
      .Because("the floors that fit ride on the digest answer; one left out only holds the seal, never masks a gap");
    List<StreamStartAnswer> starts = [.. answers.SelectMany(a => a.StreamStarts ?? [])];
    await Assert.That(starts.Select(s => s.StreamId)).IsEquivalentTo(questions)
      .Because("every start asked is answered once, across the parts, instead of the whole answer being dropped");
    await Assert.That(starts).IsEquivalentTo(coordinator.StreamStartAnswers);
    await Assert.That(answers.TrueForAll(a => a.StreamStarts is not null)).IsTrue()
      .Because("a part without the field would read, to the asker, as an origin that cannot answer the starts at all");
  }
}
