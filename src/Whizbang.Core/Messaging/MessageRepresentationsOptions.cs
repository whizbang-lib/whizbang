// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Messaging;

/// <summary>What <see cref="MessageRepresentationsValidator"/> validates when the host starts.</summary>
public sealed class MessageRepresentationsOptions {
  /// <summary>The representations: the ones generated code registered, unless a test says otherwise.</summary>
  public MessageRepresentations Representations { get; set; } = MessageRepresentations.Registered;
}

/// <summary>
/// Stops the host at startup when two types stand for one message and version (#3373). Within an assembly the build refuses it
/// (WHIZ231); only a running service sees two assemblies that each have one.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageRepresentationsTests.cs:AHostWithAConflict_DoesNotStart_AndSaysWhichTypesAsync</tests>
public sealed class MessageRepresentationsValidator : IValidateOptions<MessageRepresentationsOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, MessageRepresentationsOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var conflicts = options.Representations.FindConflicts();
    return conflicts.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(conflicts);
  }
}
