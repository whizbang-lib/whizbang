// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #3288: a rebuild picked the streams it replays, and the streams its blue-green catch-up replays again, by the
/// perspective's current event type names only. A type renamed through the pinned-type ledger keeps its former name on
/// every event stored before the rename, so a stream whose events carry only the former name was never replayed and the
/// rebuilt read model lost its row. The rebuild now reads each type under every name it is stored by, through the
/// message type catalog, as the mixed-stream allowance already did.
/// </summary>
public partial class PerspectiveRebuilderBlueGreenTests {
  private const string FORMER_NAME = "Legacy.Contracts.Renamed";

  private static readonly string _currentName = TypeNameFormatter.Format(typeof(FormerNameRenamed));
  private static readonly string _storedFormerName = TypeNameFormatter.FormatFormerName(typeof(FormerNameRenamed), FORMER_NAME);

  [Test]
  public async Task InPlace_ReplaysAStreamStoredOnlyUnderATypesFormerNameAsync() {
    var fixture = _formerNameFixture(swapper: null);
    fixture.Add(_a, 1, _storedFormerName);
    fixture.Add(_b, 2, _currentName);

    var result = await fixture.Rebuilder.RebuildInPlaceAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(fixture.Runner.Runs.Select(r => r.StreamId)).IsEquivalentTo([_a, _b])
      .Because("the stream whose only event is stored under the former name is one of the perspective's streams");
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
  }

  [Test]
  public async Task ResolveStreamIds_IncludesAStreamStoredOnlyUnderATypesFormerNameAsync() {
    var fixture = _formerNameFixture(swapper: null);
    fixture.Add(_a, 1, _storedFormerName);
    fixture.Add(_b, 2, _currentName);
    fixture.Add(_c, 3, "Unrelated.Event, Unrelated");

    var streams = await fixture.Rebuilder.ResolveStreamIdsAsync(PERSPECTIVE);

    await Assert.That(streams).IsEquivalentTo([_a, _b])
      .Because("the scoping reads the former name too, and still leaves out a stream of a type the perspective does not fold");
  }

  [Test]
  public async Task BlueGreen_ReplaysAStreamStoredOnlyUnderATypesFormerName_AndCatchesUpOneCommittedDuringTheCopyAsync() {
    var swapper = new FakeSwapper();
    var fixture = _formerNameFixture(swapper);
    fixture.Add(_a, 1, _storedFormerName);
    fixture.Add(_b, 2, _currentName);
    // A writer commits an event under the former name to a new stream D while the copy runs.
    fixture.Runner.OnFirstRun = () => fixture.Add(_d, 11, _storedFormerName);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsTrue();
    await Assert.That(fixture.Runner.Runs.Where(r => r.Phase == RebuildPhase.Replaying).Select(r => r.StreamId))
      .IsEquivalentTo([_a, _b])
      .Because("the copy replays the former-name stream into the shadow table, so the swap does not drop its row");
    await Assert.That(fixture.Runner.Runs.Where(r => r.Phase == RebuildPhase.CatchingUp).Select(r => r.StreamId))
      .IsEquivalentTo([_d])
      .Because("the catch-up sees an event committed under the former name during the copy");
    await Assert.That(fixture.Runner.Runs.Select(r => r.Table).Distinct()).IsEquivalentTo([SHADOW]);
  }

  /// <summary>
  /// #3374: a stream that only holds events a local type represents is one of the perspective's streams, with a catalog or
  /// without, in the copy and in the catch-up.
  /// </summary>
  [Test]
  public async Task ARebuild_ReplaysAStreamStoredOnlyUnderTheNameALocalTypeRepresentsAsync() {
    const string sent = "Elsewhere.Rebuilt.Happened, Elsewhere.Contracts";
    MessageRepresentations.Registered.Register(new(sent, 0, typeof(FormerNameRenamed), [], []));
    var inPlace = _formerNameFixture(swapper: null);
    inPlace.Add(_a, 1, sent);
    inPlace.Add(_b, 2, _currentName);
    inPlace.Add(_c, 3, "Unrelated.Event, Unrelated");
    await inPlace.Rebuilder.RebuildInPlaceAsync(PERSPECTIVE);

    var blueGreen = new Fixture(new FakeSwapper(), registeredEventType: _currentName);
    blueGreen.Add(_a, 1, sent);
    blueGreen.Runner.OnFirstRun = () => blueGreen.Add(_d, 11, sent);
    await blueGreen.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(inPlace.Runner.Runs.Select(r => r.StreamId)).IsEquivalentTo([_a, _b]);
    await Assert.That(blueGreen.Runner.Runs.Select(r => (r.Phase, r.StreamId))).IsEquivalentTo([(RebuildPhase.Replaying, _a), (RebuildPhase.CatchingUp, _d)]);
  }

  private static Fixture _formerNameFixture(FakeSwapper? swapper) =>
    new(swapper,
      catalog: new FormerNameCatalog(
        new MessageTypeCatalogEntry(typeof(FormerNameRenamed), TypeNameFormatter.FormatClrTypeName(typeof(FormerNameRenamed)), "event", null) {
          FormerNames = [FORMER_NAME],
        }),
      registeredEventType: _currentName);

  private sealed class FormerNameCatalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }

  private sealed record FormerNameRenamed;
}
