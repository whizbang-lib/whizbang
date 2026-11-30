// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// How detached lifecycle stages end when the host stops, bound from <c>Whizbang:DetachedStages</c> (#2683).
/// </summary>
/// <docs>operations/configuration/configuration-reference#detached-stages</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Shutdown/TrackedDetachedStageHostStopTests.cs</tests>
public sealed class DetachedStageOptions {
  /// <summary>
  /// How long a stopping host lets the detached stages still running finish before it cancels them
  /// (<c>Whizbang:DetachedStages:ShutdownGracePeriod</c>). A stage still running when it ends is canceled and logged with
  /// its stage and message. Keep it below the host's own shutdown timeout (<c>HostOptions.ShutdownTimeout</c>, 30 seconds
  /// by default), which bounds the whole stop. Zero (or a negative value) cancels them as the stop begins. Default 10 seconds.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Shutdown/TrackedDetachedStageHostStopTests.cs:WithNoGraceConfigured_TheDefaultIsTenSecondsAsync</tests>
  public TimeSpan ShutdownGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Binds <see cref="DetachedStageOptions"/> from <c>Whizbang:DetachedStages</c>. The section is named literally at the
/// call so the configuration binder source generator compiles the bind to typed assignments. A host without the
/// section keeps the code values.
/// </summary>
/// <docs>operations/configuration/configuration-reference#detached-stages</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Shutdown/TrackedDetachedStageHostStopTests.cs</tests>
internal sealed class ConfigureDetachedStageOptions(IConfiguration configuration) : IConfigureOptions<DetachedStageOptions> {
  public void Configure(DetachedStageOptions options) {
#pragma warning disable IL2026, IL3050 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    configuration.GetSection("Whizbang:DetachedStages").Bind(options);
#pragma warning restore IL2026, IL3050
  }
}
