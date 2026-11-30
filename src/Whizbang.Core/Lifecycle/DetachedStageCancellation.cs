// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// The token a detached lifecycle stage runs on: the host's stopping token, or none when there is no host (#2661).
/// </summary>
/// <remarks>
/// A detached stage outlives the dispatch that starts it, so it never runs on that dispatch's token: a lease that is
/// canceled when the dispatch returns, or a caller's token that ends with the caller's call, ended the stage as if the
/// host were stopping, and the receptor never ran. The only thing that stops a detached stage is the host stopping.
/// </remarks>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-run-until-the-host-stops</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Lifecycle/DetachedStageTokenTests.cs</tests>
internal static class DetachedStageCancellation {
  /// <summary>The host's stopping token, or <see cref="CancellationToken.None"/> when no host is registered.</summary>
  /// <param name="services">Any provider of the application's services.</param>
  internal static CancellationToken HostStopping(IServiceProvider services) =>
    services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
}
