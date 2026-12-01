// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The capabilities Whizbang checks on its own seams (#2712). An application declares its own beside these with
/// <see cref="OperatingModeServiceCollectionExtensions.AddOperatingCapability"/>. Capability names compare without
/// regard to case.
/// </summary>
/// <docs>operations/operating-mode/modes-and-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs</tests>
public static class OperatingCapabilities {
  /// <summary>Relaying outbox rows and every other publish or send to the broker.</summary>
  public const string MESSAGING_RELAY = "whizbang.messaging.relay";

  /// <summary>Subscribing to and receiving from the broker, including draining its dead-letter queues.</summary>
  public const string MESSAGING_CONSUME = "whizbang.messaging.consume";

  /// <summary>Creating broker entities (topics, subscriptions, queues, exchanges, rules).</summary>
  public const string PROVISIONING = "whizbang.provisioning";

  /// <summary>
  /// Deleting and recreating a broker entity (a subscription recreated to change a setting the broker cannot change in
  /// place). Destructive, so it is denied in every built-in mode but Normal.
  /// </summary>
  public const string PROVISIONING_RECREATE = "whizbang.provisioning.recreate";

  /// <summary>Firing due schedules.</summary>
  public const string SCHEDULES = "whizbang.schedules";

  /// <summary>Accepting new commands.</summary>
  public const string COMMANDS_ACCEPT = "whizbang.commands.accept";

  /// <summary>
  /// The umbrella for anything that leaves the system. A declared capability takes this capability's outcome in every
  /// mode its declaration leaves out, so a new mode suppresses an effect wherever it suppresses external effects.
  /// Checking a capability nobody declared throws (WHIZ708).
  /// </summary>
  public const string EXTERNAL = "whizbang.external";

  /// <summary>Every built-in capability.</summary>
  public static IReadOnlyList<string> BuiltIn { get; } =
    [MESSAGING_RELAY, MESSAGING_CONSUME, PROVISIONING, PROVISIONING_RECREATE, SCHEDULES, COMMANDS_ACCEPT, EXTERNAL];

  /// <summary>
  /// True for the capabilities that talk to the broker (relay, consume, provisioning, recreate). Outside Normal they
  /// are allowed only on a broker the environment fence has bound to this environment and that is not protected.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>Whether it is a messaging capability.</returns>
  public static bool IsMessaging(string capability) =>
    string.Equals(capability, MESSAGING_RELAY, StringComparison.OrdinalIgnoreCase)
    || string.Equals(capability, MESSAGING_CONSUME, StringComparison.OrdinalIgnoreCase)
    || string.Equals(capability, PROVISIONING, StringComparison.OrdinalIgnoreCase)
    || string.Equals(capability, PROVISIONING_RECREATE, StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// True for the capabilities held while the state is not yet resolved (the messaging capabilities and schedules):
  /// nothing reaches the broker or fires before the environment fence has run.
  /// </summary>
  /// <param name="capability">A capability name.</param>
  /// <returns>Whether it waits for resolution.</returns>
  public static bool WaitsForResolution(string capability) =>
    IsMessaging(capability) || string.Equals(capability, SCHEDULES, StringComparison.OrdinalIgnoreCase);
}
