// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// A receptor refuses a command by throwing <see cref="CommandRefusedException"/> (#2653). One classifier,
/// <see cref="CommandRefusal.Find"/>, recognizes it wherever it is wrapped, and <see cref="CommandRefusal.EventFor"/>
/// builds the event that tells the sender: the app's own refusal when it supplied one, otherwise the framework's
/// <see cref="CommandRefused"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/CommandRefusal.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/CommandRefusedException.cs</code-under-test>
[Category("Messaging")]
public class CommandRefusalTests {
  private sealed record PlaceOrder(Guid OrderId) : ICommand;

  private sealed record OrderRefused(string Code, string Reason, Guid OrderId) : IRefusal;

  [Test]
  public async Task Exception_CodeAndReason_AreCarriedAndNameTheRefusalAsync() {
    var refused = new CommandRefusedException("out-of-stock", "Item 42 is out of stock");

    await Assert.That(refused.Code).IsEqualTo("out-of-stock");
    await Assert.That(refused.Reason).IsEqualTo("Item 42 is out of stock");
    await Assert.That(refused.Refusal).IsNull()
      .Because("with only a code and a reason the framework's default refusal event is sent");
    await Assert.That(refused.Message).Contains("out-of-stock").And.Contains("Item 42 is out of stock");
  }

  [Test]
  public async Task Exception_AppRefusal_TakesItsCodeAndReasonAsync() {
    var appRefusal = new OrderRefused("credit-limit", "Over the credit limit", Guid.CreateVersion7());

    var refused = new CommandRefusedException(appRefusal);

    await Assert.That(refused.Refusal).IsSameReferenceAs(appRefusal);
    await Assert.That(refused.Code).IsEqualTo("credit-limit");
    await Assert.That(refused.Reason).IsEqualTo("Over the credit limit");
  }

  [Test]
  public async Task Exception_NullArguments_AreRejectedAsync() {
    await Assert.That(() => new CommandRefusedException(null!, "reason")).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => new CommandRefusedException("code", (string)null!)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => new CommandRefusedException((IRefusal)null!)).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task Exception_StandardConstructors_RefuseWithoutACodeAsync() {
    var inner = new InvalidOperationException("cause");

    var bare = new CommandRefusedException();
    var withMessage = new CommandRefusedException("Not allowed");
    var withInner = new CommandRefusedException("Not allowed", inner);

    await Assert.That(bare.Code).IsEqualTo(CommandRefusedException.UNSPECIFIED_CODE);
    await Assert.That(withMessage.Code).IsEqualTo(CommandRefusedException.UNSPECIFIED_CODE);
    await Assert.That(withMessage.Reason).IsEqualTo("Not allowed");
    await Assert.That(withInner.Reason).IsEqualTo("Not allowed");
    await Assert.That(withInner.InnerException).IsSameReferenceAs(inner);
    await Assert.That(bare.Reason).IsNotEmpty();
  }

  [Test]
  public async Task Exception_StandardConstructorsWithNoMessage_GiveTheDefaultReasonAsync() {
    var withNull = new CommandRefusedException((string?)null);
    var withNullAndInner = new CommandRefusedException(null, new InvalidOperationException("cause"));

    await Assert.That(withNull.Reason).IsEqualTo(new CommandRefusedException().Reason);
    await Assert.That(withNullAndInner.Reason).IsEqualTo(new CommandRefusedException().Reason);
    await Assert.That(withNullAndInner.Code).IsEqualTo(CommandRefusedException.UNSPECIFIED_CODE);
  }

  [Test]
  public async Task Find_Direct_ReturnsTheRefusalAsync() {
    var refused = new CommandRefusedException("c", "r");

    await Assert.That(CommandRefusal.Find(refused)).IsSameReferenceAs(refused);
  }

  [Test]
  public async Task Find_WrappedAsAnInnerException_ReturnsTheRefusalAsync() {
    var refused = new CommandRefusedException("c", "r");

    await Assert.That(CommandRefusal.Find(new InvalidOperationException("outer", new InvalidOperationException("mid", refused))))
      .IsSameReferenceAs(refused)
      .Because("validation code deep in a call chain may be wrapped before it reaches the pipeline");
  }

  [Test]
  public async Task Find_InsideAnAggregate_ReturnsTheRefusalAsync() {
    var refused = new CommandRefusedException("c", "r");

    await Assert.That(CommandRefusal.Find(new AggregateException(new InvalidOperationException("other"), refused)))
      .IsSameReferenceAs(refused);
  }

  [Test]
  public async Task Find_AnyOtherFailure_IsNotARefusalAsync() {
    await Assert.That(CommandRefusal.Find(new InvalidOperationException("x", new TimeoutException()))).IsNull()
      .Because("every other exception keeps its retry and dead-letter handling");
    await Assert.That(CommandRefusal.Find(new AggregateException(new InvalidOperationException("x")))).IsNull();
    await Assert.That(CommandRefusal.Find(new AggregateException())).IsNull();
  }

  [Test]
  public async Task EventFor_CodeAndReason_IsTheDefaultRefusalNamingTheCommandAsync() {
    var command = new PlaceOrder(Guid.CreateVersion7());
    var envelope = _envelope(command);

    var refusal = CommandRefusal.EventFor(new CommandRefusedException("out-of-stock", "No stock"), command, envelope);

    var refusedEvent = await Assert.That(refusal).IsTypeOf<CommandRefused>();
    await Assert.That(refusedEvent!.Code).IsEqualTo("out-of-stock");
    await Assert.That(refusedEvent.Reason).IsEqualTo("No stock");
    await Assert.That(refusedEvent.CommandId).IsEqualTo(envelope.MessageId.Value)
      .Because("the sender matches the refusal to the command it sent by the command's id");
    await Assert.That(refusedEvent.CommandType).IsEqualTo(TypeNameFormatter.Format(typeof(PlaceOrder)));
  }

  [Test]
  public async Task EventFor_AppRefusal_IsSentInsteadOfTheDefaultAsync() {
    var command = new PlaceOrder(Guid.CreateVersion7());
    var appRefusal = new OrderRefused("credit-limit", "Over the limit", command.OrderId);

    var refusal = CommandRefusal.EventFor(new CommandRefusedException(appRefusal), command, _envelope(command));

    await Assert.That(refusal).IsSameReferenceAs(appRefusal);
  }

  [Test]
  public async Task DefaultRefusal_IsEphemeralAsync() {
    // Locks owner decision 3 (#2653): the framework's refusal is not kept on the stream by default.
    IRefusal refusal = new CommandRefused { Code = "c", Reason = "r", CommandType = "T", CommandId = Guid.CreateVersion7() };

    await Assert.That(refusal is IEphemeralEvent).IsTrue();
  }

  [Test]
  public async Task DefaultRefusal_RoundTripsThroughTheFrameworksOwnJsonContextAsync() {
    // The default refusal must work with nothing registered by the app: the framework's own JSON context carries it.
    var options = JsonContextRegistry.CreateCombinedOptions();
    var refusal = new CommandRefused { Code = "c", Reason = "r", CommandType = "T, A", CommandId = Guid.CreateVersion7() };

    var json = JsonSerializer.Serialize(refusal, options.GetTypeInfo(typeof(CommandRefused)));
    var back = (CommandRefused?)JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(CommandRefused)));

    await Assert.That(back).IsEqualTo(refusal);
  }

  private static MessageEnvelope<PlaceOrder> _envelope(PlaceOrder command) =>
    new() {
      MessageId = MessageId.New(),
      Payload = command,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
}
