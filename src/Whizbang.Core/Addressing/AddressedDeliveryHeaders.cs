// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Routing;

namespace Whizbang.Core.Addressing;

/// <summary>
/// The message properties addressed delivery stamps (#2847): Service Bus application properties and RabbitMQ headers,
/// each a boolean <see langword="true"/>, because correlation rules and headers bindings compare typed values (C13).
/// </summary>
/// <remarks>
/// A stamping publisher always sets <see cref="MARKER"/>; then either <see cref="BROADCAST"/> or one
/// <see cref="RecipientFor"/> property per service the consumer directory names for the message's type. A subscription
/// that is not in Addressed mode ignores all of them.
/// </remarks>
/// <docs>messaging/addressed-delivery#what-a-publisher-stamps</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryOptionsTests.cs:Headers_AreTheDesignsNames_AndARecipientUsesTheOneServiceNameNormalizerAsync</tests>
public static class AddressedDeliveryHeaders {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>Set on every message a stamping publisher sends, so its absence identifies a publisher that does not stamp.</summary>
  public const string MARKER = "whizbang.addressed";

  /// <summary>Set when the publisher addresses the message to every service: its directory is not settled, or the type
  /// is framework traffic or cannot be read.</summary>
  public const string BROADCAST = "whizbang.broadcast";

  /// <summary>The prefix of a recipient property, <c>whizbang.to.&lt;service&gt;</c>.</summary>
  public const string RECIPIENT_PREFIX = "whizbang.to.";
#pragma warning restore CA1707

  /// <summary>
  /// The recipient property for <paramref name="serviceName"/>, built with the one service-name normalizer the
  /// subscription's own rule uses (<see cref="CommandInboxNaming.NormalizeServiceName"/>), so the two cannot disagree (C9).
  /// </summary>
  /// <param name="serviceName">The consuming service's name, in any form.</param>
  /// <returns>The property name.</returns>
  public static string RecipientFor(string serviceName) => RECIPIENT_PREFIX + CommandInboxNaming.NormalizeServiceName(serviceName);
}
