// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// The token a detached lifecycle stage runs on: canceled when the host's stop has run out the detached stages' grace
/// period (#2661, #2683), or none when the container has no host.
/// </summary>
/// <remarks>
/// A detached stage outlives the dispatch that starts it, so it never runs on that dispatch's token: a lease that is
/// canceled when the dispatch returns, or a caller's token that ends with the caller's call, ended the stage as if the
/// host were stopping, and the receptor never ran. The only thing that stops a detached stage is the host stopping, and
/// then only once <see cref="DetachedStageOptions.ShutdownGracePeriod"/> has passed.
/// </remarks>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-run-until-the-host-stops</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/DetachedStageTokenTests.cs</tests>
internal static class DetachedStageCancellation {
  /// <summary>
  /// The container's <see cref="DetachedStageShutdown"/> token, or <see cref="CancellationToken.None"/> in a container
  /// without the framework's defaults.
  /// </summary>
  /// <param name="services">Any provider of the application's services.</param>
  internal static CancellationToken HostStopping(IServiceProvider services) =>
    services.GetService<DetachedStageShutdown>()?.Token ?? CancellationToken.None;
}
