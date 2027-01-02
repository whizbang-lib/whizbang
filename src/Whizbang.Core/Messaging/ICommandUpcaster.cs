// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Turns a command another service still sends in an older form into the one this service handles, before its handler runs
/// (#2837). <see cref="IEventUpcaster"/> does the same for events. A command sent in memory is never converted.
/// </summary>
/// <remarks>
/// The same rules: pure and deterministic, no I/O, no clock, no randomness, no reflection. A command retried or delivered
/// again is converted again, and has to become the same command.
/// </remarks>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ConvertedMessageHandlingTests.cs</tests>
public interface ICommandUpcaster {
  /// <summary>
  /// The command types this upcaster reads. Their inboxes are subscribed to because of it, so one left out never arrives.
  /// </summary>
  IReadOnlyList<Type> SourceTypes { get; }

  /// <summary>The command types it makes.</summary>
  IReadOnlyList<Type> TargetTypes { get; }

  /// <summary>Whether this upcaster converts the command.</summary>
  /// <param name="received">The command, possibly already converted by an earlier upcaster.</param>
  /// <param name="contract">
  /// The version it was sent as, or the one an earlier upcaster made of it. Null means not known, and never version 1.
  /// </param>
  bool CanUpcast(ICommand received, MessageContractStamp? contract);

  /// <summary>Converts the command. Called only when <see cref="CanUpcast"/> said yes.</summary>
  /// <param name="received">The command to convert.</param>
  ICommand Upcast(ICommand received);

  /// <summary>
  /// Whether a handler of the type this upcaster replaces still runs for a command it converted, given the command as it was.
  /// Without an override none does.
  /// </summary>
  /// <param name="receptorType">The handler's class.</param>
  bool AlsoDeliverOriginalTo(Type receptorType) => false;
}
