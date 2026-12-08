// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2928: a type-level re-check is answered whatever the origin finds, naming the types it was asked about, so a type the
/// answer names no digest of (the origin holds nothing digest-eligible of it, as for an ephemeral type) is judged by the
/// rule both sides fold by: the store closes its rows when this service holds nothing of it either.
/// </summary>
/// <docs>resilience/stream-integrity#a-type-neither-side-holds-heals-its-lanes</docs>
public partial class IntegrityManifestReceptorTests {
  private const string ABSENT_TYPE = "Contracts.TypeY";
  private const string UNKEPT_TYPE = "Contracts.Unkept";

  [Test]
  public async Task ManifestReceptor_ACompleteTypeRecheck_AsksTheStoreToCloseTheAskedTypesItNamesNoDigestOfAsync() {
    var (coordinator, receptor) = _absentTypesFixture();

    await receptor.HandleAsync(_typeRecheck(coordinator, [], [ABSENT_TYPE, UNKEPT_TYPE]));

    var (origin, types) = coordinator.AbsentTypeHeals.Single();
    await Assert.That(origin).IsEqualTo(coordinator.OriginId);
    await Assert.That(types).IsEquivalentTo([ABSENT_TYPE])
      .Because("a type this service does not keep is not compared, so it is never judged");
  }

  [Test]
  public async Task ManifestReceptor_ACompleteTypeRecheck_NamingADigestOfEveryAskedType_ClosesNothingByAbsenceAsync() {
    var (coordinator, receptor) = _absentTypesFixture();
    coordinator.ReceivedTypeDigests = [_typeDigest(LANE_TYPE, 41, 42, 5)];

    await receptor.HandleAsync(_typeRecheck(coordinator, [_typeDigest(LANE_TYPE, 41, 42, 5)], [LANE_TYPE]));

    await Assert.That(coordinator.AbsentTypeHeals).IsEmpty().Because("every asked type was answered, so the comparison judges them");
  }

  [Test]
  [Arguments(true, 1, true)]     // a windowed type answer proves its window only
  [Arguments(false, 2, true)]    // part of an answer in several chunks
  [Arguments(false, 1, false)]   // an origin that predates naming the asked types
  public async Task ManifestReceptor_ATypeRecheckThatIsNotTheWholeAnswer_ClosesNothingByAbsenceAsync(
      bool windowed, int chunks, bool namesTypes) {
    var (coordinator, receptor) = _absentTypesFixture();
    var answer = _typeRecheck(coordinator, [_typeDigest(LANE_TYPE, 41, 42, 5)], namesTypes ? [LANE_TYPE, ABSENT_TYPE] : [])
      with { ChunkCount = chunks, ComputedThrough = windowed ? 300 : null, SinceSequence = windowed ? 0 : null };

    await receptor.HandleAsync(answer);

    await Assert.That(coordinator.AbsentTypeHeals).IsEmpty()
      .Because("only the whole answer over the whole history says the origin holds nothing of a type");
  }

  [Test]
  public async Task ManifestReceptor_ATypeRecheckThatNamesNoAskedType_ClosesNothingByAbsenceAsync() {
    var (coordinator, receptor) = _absentTypesFixture();

    await receptor.HandleAsync(_typeRecheck(coordinator, [_typeDigest(LANE_TYPE, 41, 42, 5)], null));

    await Assert.That(coordinator.AbsentTypeHeals).IsEmpty()
      .Because("an origin that predates naming the asked types says nothing of the types it holds nothing of");
  }

  [Test]
  public async Task RequestReceptor_ATypeLevelRecheck_WithNoDigestToAnswer_IsAnsweredNamingTheTypesAsync() {
    var coordinator = new AuditCoordinator();
    var transport = new CaptureTransport();
    var sp = _provider(coordinator, transport);
    var receptor = new IntegrityManifestRequestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestRequestReceptor>.Instance);

    await receptor.HandleAsync(_windowedAsk(since: 0) with { Windowed = false, Recheck = true, EventTypes = [ABSENT_TYPE] });

    var answer = _deserializeManifest(transport.Published.Single().Envelope);
    await Assert.That(answer.Digests).IsEmpty();
    await Assert.That(answer.RequestedEventTypes).IsEquivalentTo([ABSENT_TYPE])
      .Because("silence would leave the asker unable to tell a type held nowhere from a lost answer");
    await Assert.That((answer.Recheck, answer.Level, answer.ChunkCount, answer.ComputedThrough))
      .IsEqualTo((true, ManifestLevel.Types, 1, (long?)null));
  }

  private static (AuditCoordinator Coordinator, IntegrityManifestReceptor Receptor) _absentTypesFixture() {
    var coordinator = new AuditCoordinator();
    var sp = _provider(coordinator, new CaptureTransport(), new StreamIntegrityOptions { PublishReportEvents = false },
      consumers: new ConsumesOnly(LANE_TYPE, ABSENT_TYPE));
    return (coordinator, new IntegrityManifestReceptor(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityManifestReceptor>.Instance));
  }

  private static IntegrityManifest _typeRecheck(AuditCoordinator coordinator, List<StreamDigest> digests, List<string>? asked) =>
    _manifest(coordinator, digests, ManifestLevel.Types) with { Recheck = true, ChunkCount = 1, RequestedEventTypes = asked };
}
