// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #3103: a blue-green rebuild swapped even when streams failed to replay. A failed stream has no row in the shadow, so the
/// swap removed its live row. Before the swap, under the write lock, each still-failed stream's live row is now copied
/// into the shadow; after it, a rebuild of those streams is requested, at most <see cref="PerspectiveRebuilder.MAX_FAILED_STREAMS_REQUESTED"/>
/// of them; and the outcome says exactly what happened to them.
/// </summary>
public partial class PerspectiveRebuilderBlueGreenTests {
  private static readonly Guid _failed = Guid.Parse("00000000-0000-0000-0000-0000000000ff");

  [Test]
  public async Task Swap_WithAFailedStream_KeepsThatStreamsLiveRowAsync() {
    var swapper = new FakeSwapper();
    var requests = new RecordingRequests();
    var fixture = new Fixture(swapper, requests: requests);
    fixture.Add(_a, 1);
    fixture.Add(_failed, 2);
    fixture.Add(_b, 3);
    fixture.Runner.FailFor.Add(_failed);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(result.Success).IsFalse().Because("a rebuild with a failed stream is never a plain success");
    await Assert.That((result.StreamsProcessed, result.StreamsFailed)).IsEqualTo((2, 1));
    await Assert.That(swapper.Calls).IsEquivalentTo(
      ["find", "create " + TABLE, "swap " + TABLE + "->" + SHADOW + " keep 00:00:10", $"copy {TABLE}->{SHADOW} [{_failed}]"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the failed stream's live row is copied into the shadow inside the swap, under its write lock");
    await Assert.That(requests.Commands.Count).IsEqualTo(1);
    var request = requests.Commands[0];
    await Assert.That((request.PerspectiveNames!.Single(), request.Mode, request.IncludeStreamIds!.Single()))
      .IsEqualTo((PERSPECTIVE, RebuildMode.SelectedStreams, _failed))
      .Because("a rebuild of the failed streams alone is requested once the swap is done");
    await Assert.That(result.Error).IsEqualTo(
      $"1 of 3 stream(s) failed to replay: {_failed}. Their live rows were kept unchanged in the rebuilt table, and a rebuild "
      + "of them was requested. The 2 stream(s) that rebuilt are kept; each failure is logged with its exception.");
  }

  [Test]
  public async Task Swap_WithAFailedStream_AndNoWayToRequestARebuild_KeepsTheRow_AndSaysHowToRebuildItAsync() {
    var swapper = new FakeSwapper();
    var fixture = new Fixture(swapper);
    fixture.Add(_a, 1);
    fixture.Add(_failed, 2);
    fixture.Runner.FailFor.Add(_failed);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(swapper.Calls).Contains($"copy {TABLE}->{SHADOW} [{_failed}]");
    await Assert.That(result.Error).IsEqualTo(
      $"1 of 2 stream(s) failed to replay: {_failed}. Their live rows were kept unchanged in the rebuilt table; this service "
      + "has no rebuild request handler, so rebuild them with RebuildStreamsAsync. The 1 stream(s) that rebuilt are kept; "
      + "each failure is logged with its exception.");
  }

  [Test]
  public async Task Swap_WithAFailedStream_WhoseRebuildRequestFails_KeepsTheRow_AndSaysSoAsync() {
    var swapper = new FakeSwapper();
    var fixture = new Fixture(swapper, requests: new RecordingRequests { Failure = new InvalidOperationException("no store") });
    fixture.Add(_a, 1);
    fixture.Add(_failed, 2);
    fixture.Runner.FailFor.Add(_failed);

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(swapper.Calls).Contains($"copy {TABLE}->{SHADOW} [{_failed}]");
    await Assert.That(result.Error).IsEqualTo(
      $"1 of 2 stream(s) failed to replay: {_failed}. Their live rows were kept unchanged in the rebuilt table; requesting "
      + "their rebuild failed (no store), so rebuild them with RebuildStreamsAsync. The 1 stream(s) that rebuilt are kept; "
      + "each failure is logged with its exception.");
  }

  [Test]
  public async Task Swap_WithMoreFailedStreamsThanTheRequestBound_RequestsTheBound_AndSaysSoAsync() {
    var swapper = new FakeSwapper();
    var requests = new RecordingRequests();
    var fixture = new Fixture(swapper, requests: requests);
    var failing = Enumerable.Range(1, PerspectiveRebuilder.MAX_FAILED_STREAMS_REQUESTED + 1)
      .Select(i => Guid.Parse($"00000000-0000-0000-0001-{i:D12}")).ToList();
    foreach (var stream in failing) {
      fixture.Add(stream, 1);
      fixture.Runner.FailFor.Add(stream);
    }

    var result = await fixture.Rebuilder.RebuildBlueGreenAsync(PERSPECTIVE);

    await Assert.That(requests.Commands.Single().IncludeStreamIds!.Length).IsEqualTo(PerspectiveRebuilder.MAX_FAILED_STREAMS_REQUESTED);
    await Assert.That(result.Error).Contains(
      $"Their live rows were kept unchanged in the rebuilt table, and a rebuild of the first {PerspectiveRebuilder.MAX_FAILED_STREAMS_REQUESTED} "
      + "of them was requested; rebuild the rest with RebuildStreamsAsync.");
  }

  /// <summary>Records each rebuild request, or fails it.</summary>
  private sealed class RecordingRequests : IPerspectiveRebuildRequestHandler {
    public List<RebuildPerspectiveCommand> Commands { get; } = [];
    public Exception? Failure { get; init; }

    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      if (Failure is not null) {
        return ValueTask.FromException(Failure);
      }
      Commands.Add(message);
      return ValueTask.CompletedTask;
    }
  }
}
