// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A held row whose dispatch runs a receptor declared long-running is renewed up to its own allowance instead of the
/// sweep's cap (#3427). The allowance is the dispatch's: a row waiting for its commit is back under the sweep's cap,
/// and every other row never left it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/InboxChannelWriter.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
public class InboxChannelWriterRenewalAllowanceTests {
  private static readonly TimeSpan _half = TimeSpan.FromSeconds(150);

  private static InboxWork _work() {
    var id = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Contracts.Maintenance, Contracts",
    };
  }

  private static int _renewalsUntilLapsed(InboxChannelWriter writer, FakeTimeProvider time, Guid id, int cap) {
    var renewals = 0;
    while (true) {
      time.Advance(_half);
      var sweep = writer.SweepLeases(_half, cap);
      if (sweep.Lapsed.Count > 0) {
        return renewals;
      }
      renewals += sweep.Renew.Contains(id) ? 1 : 0;
    }
  }

  [Test]
  public async Task ARowWithAnAllowance_IsRenewedUpToIt_NotToTheSweepsCapAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var writer = new InboxChannelWriter(time);
    var declared = _work();
    var other = _work();
    await writer.WriteAsync(declared);
    await writer.WriteAsync(other);
    _ = writer.TryBeginDispatch(declared.MessageId);
    _ = writer.TryBeginDispatch(other.MessageId);

    writer.AllowRenewals(declared.MessageId, 5);

    var renewedOther = 0;
    var renewedDeclared = 0;
    for (var pass = 0; pass < 8; pass++) {
      time.Advance(_half);
      var sweep = writer.SweepLeases(_half, maxRenewals: 2);
      renewedOther += sweep.Renew.Contains(other.MessageId) ? 1 : 0;
      renewedDeclared += sweep.Renew.Contains(declared.MessageId) ? 1 : 0;
    }
    await Assert.That(renewedDeclared).IsEqualTo(5);
    await Assert.That(renewedOther).IsEqualTo(2).Because("a row with no allowance keeps the sweep's cap");
    await Assert.That(writer.IsInFlight(declared.MessageId)).IsFalse().Because("past its allowance the row is no longer held");
  }

  [Test]
  public async Task AnAllowanceBelowTheSweepsCap_IsTheRowsCapAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var writer = new InboxChannelWriter(time);
    var work = _work();
    await writer.WriteAsync(work);
    _ = writer.TryBeginDispatch(work.MessageId);

    writer.AllowRenewals(work.MessageId, 1);

    await Assert.That(_renewalsUntilLapsed(writer, time, work.MessageId, cap: 6)).IsEqualTo(1)
      .Because("a stated maximum replaces the default, shorter or longer");
  }

  [Test]
  public async Task OnceItsCommitIsPending_TheRowIsBackUnderTheSweepsCapAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var writer = new InboxChannelWriter(time);
    var work = _work();
    await writer.WriteAsync(work);
    _ = writer.TryBeginDispatch(work.MessageId);
    writer.AllowRenewals(work.MessageId, 50);

    writer.MarkCommitPending(work.MessageId);

    await Assert.That(_renewalsUntilLapsed(writer, time, work.MessageId, cap: 2)).IsEqualTo(2)
      .Because("the allowance is for the handler's run; the wait for the commit is bounded as every row's is");
  }

  [Test]
  public async Task AnAllowanceForARowThatIsNotHeld_IsIgnoredAsync() {
    var writer = new InboxChannelWriter(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    var unknown = (Guid)TrackedGuid.New();

    writer.AllowRenewals(unknown, 5);

    await Assert.That(writer.IsInFlight(unknown)).IsFalse();
  }

  [Test]
  public async Task AWriterThatDoesNotTrackRows_IgnoresAnAllowanceAsync() {
    IInboxChannelWriter writer = new UntrackedWriter();

    writer.AllowRenewals((Guid)TrackedGuid.New(), 5);

    await Assert.That(writer.SweepLeases(_half, 1)).IsSameReferenceAs(InboxLeaseSweep.Empty);
  }

  private sealed class UntrackedWriter : IInboxChannelWriter {
    public System.Threading.Channels.ChannelReader<InboxWork> Reader => throw new NotSupportedException();
    public System.Threading.Tasks.ValueTask WriteAsync(InboxWork work, System.Threading.CancellationToken ct = default) => throw new NotSupportedException();
    public bool TryWrite(InboxWork work) => throw new NotSupportedException();
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() { }
    public event Action? OnNewInboxWorkAvailable { add { /* never raised */ } remove { /* nothing was attached */ } }
    public void SignalNewInboxWorkAvailable() { }
  }
}
