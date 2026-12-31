// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3421: a fetch returns the rows as they stood when it read them, so one let go while it ran is told apart from one still
/// to be done, and whether it failed or was finished. What is remembered for that lasts as long as a fetch that needs it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/InboxChannelWriter.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
[Category("Messaging")]
public sealed class InboxChannelWriterOpenFetchTests {
  private static async Task<Guid> _dispatchingAsync(InboxChannelWriter writer) {
    var id = (Guid)TrackedGuid.New();
    await writer.WriteAsync(new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Contracts.Orders.OrderPlaced, Contracts",
    });
    _ = writer.TryBeginDispatch(id);
    return id;
  }

  [Test]
  public async Task ARowHeldHere_IsPassedOver_AndOneWhoseFailureIsPendingAsFailedAsync() {
    var writer = new InboxChannelWriter();
    var (dispatching, failed) = (await _dispatchingAsync(writer), await _dispatchingAsync(writer));
    _ = writer.HoldUntilFailureLands(failed);

    var mark = writer.BeginFetch();

    await Assert.That(writer.Examine(dispatching, mark)).IsEqualTo(InboxFetchedRow.Held);
    await Assert.That(writer.Examine(failed, mark)).IsEqualTo(InboxFetchedRow.Failed);
    await Assert.That(writer.Examine((Guid)TrackedGuid.New(), mark)).IsEqualTo(InboxFetchedRow.New);
  }

  [Test]
  public async Task ARowLetGoWhileAFetchRuns_IsPassedOverForThatFetch_AndNewToALaterOneAsync() {
    var writer = new InboxChannelWriter();
    var (committed, failed) = (await _dispatchingAsync(writer), await _dispatchingAsync(writer));
    _ = writer.HoldUntilFailureLands(failed);
    var during = writer.BeginFetch();

    writer.RemoveInFlight(committed);
    writer.ReleaseLandedFailure(failed);
    var after = writer.BeginFetch();

    await Assert.That(writer.Examine(committed, during)).IsEqualTo(InboxFetchedRow.Held);
    await Assert.That(writer.Examine(failed, during)).IsEqualTo(InboxFetchedRow.Failed);
    await Assert.That(writer.Examine(committed, after)).IsEqualTo(InboxFetchedRow.New);
    await Assert.That(writer.Examine(failed, after)).IsEqualTo(InboxFetchedRow.New);
  }

  [Test]
  public async Task WhatIsRemembered_LastsAsLongAsAFetchThatNeedsItAsync() {
    var writer = new InboxChannelWriter();
    var rows = new[] { await _dispatchingAsync(writer), await _dispatchingAsync(writer), await _dispatchingAsync(writer) };

    writer.RemoveInFlight(rows[0]);
    var withNoFetch = writer.OpenFetches;
    var first = writer.BeginFetch();
    writer.RemoveInFlight(rows[1]);
    var second = writer.BeginFetch();
    writer.RemoveInFlight(rows[2]);
    var withBoth = writer.OpenFetches;
    writer.EndFetch(first);
    var withTheSecond = writer.OpenFetches;
    var stillSeen = writer.Examine(rows[2], second);
    writer.EndFetch(second);

    await Assert.That(withNoFetch).IsEqualTo((0, 0));
    await Assert.That(withBoth).IsEqualTo((2, 2));
    await Assert.That(withTheSecond).IsEqualTo((1, 1)).Because("only the first fetch could have read the row let go before the second began");
    await Assert.That(stillSeen).IsEqualTo(InboxFetchedRow.Held);
    await Assert.That(writer.OpenFetches).IsEqualTo((0, 0));
  }
}
