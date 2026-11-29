// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;

namespace Whizbang.Core;

/// <summary>
/// The framework's default refusal event (#2653): sent when a receptor throws
/// <see cref="CommandRefusedException"/> with a code and a reason and no refusal event of the app's own. It names the
/// refused command by its id and type, and its envelope carries the command's correlation and scope, so a receptor, a
/// tag hook or a notification can tell the sender and roll back an optimistic change.
/// </summary>
/// <remarks>
/// It is ephemeral: it is not kept as part of any stream's history. It is written on a stream of its own, keyed by the
/// refused command's id.
/// </remarks>
/// <docs>fundamentals/receptors/command-refusal#the-default-refusal-event</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CommandRefusalTests.cs:EventFor_CodeAndReason_IsTheDefaultRefusalNamingTheCommandAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CommandRefusalTests.cs:DefaultRefusal_IsEphemeralAsync</tests>
[PinnedId("3f1c9a52-6b0e-4d7a-9e83-5a2d71c4b6e9")]
public sealed record CommandRefused : IRefusal, IEphemeralEvent {
  /// <inheritdoc />
  public required string Code { get; init; }

  /// <inheritdoc />
  public required string Reason { get; init; }

  /// <summary>The refused command's type, in its wire form (<c>Namespace.Type, Assembly</c>).</summary>
  public required string CommandType { get; init; }

  /// <summary>The refused command's message id, which the sender matches the refusal to.</summary>
  [StreamId]
  public required Guid CommandId { get; init; }
}
