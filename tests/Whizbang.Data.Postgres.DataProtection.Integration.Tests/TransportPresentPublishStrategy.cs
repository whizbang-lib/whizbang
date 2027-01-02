// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// The publish strategy of a host that has a transport, for a claim worker a test builds by hand (#3426): it reports
/// itself configured, as the interface's default says, so the worker claims as an instance with a transport does. The
/// claim worker only asks whether a transport is present and never publishes.
/// </summary>
internal sealed class TransportPresentPublishStrategy : IMessagePublishStrategy {
  /// <summary>The shared instance; the type carries no state.</summary>
  public static TransportPresentPublishStrategy Instance { get; } = new();

  private TransportPresentPublishStrategy() { }

  /// <inheritdoc />
  public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <inheritdoc />
  public Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) =>
    throw new NotSupportedException("The claim worker publishes nothing.");
}
