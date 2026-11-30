// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Component.Tests.DetachedTokens;
using Whizbang.Core.Component.Tests.Generated;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// #2661 on the local dispatch path, against the real generated dispatcher: PostLifecycleDetached is started by the
/// call that handled the message and runs on past it. It ran on the caller's token, so a caller that canceled its
/// token once the call returned (a finished request, say) ended the stage as if the host were stopping.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/LifecycleTrackingState.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#post-lifecycle</docs>
public class LocalDetachedStageTokenComponentTests {
  [Test]
  [Timeout(30000)]
  public async Task LocalInvoke_ACallersTokenCanceledAfterTheCallReturned_LeavesTheDetachedStageRunningAsync(CancellationToken cancellationToken) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<ILifecycleCoordinator>(new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance));
    services.AddSingleton<IEnvelopeSerializer>(new PolicyContextKeepingEnvelopeSerializer());
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    await using var provider = services.BuildServiceProvider();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var id = Guid.CreateVersion7();
    var probe = LocalDetachedTokenProbe.For(id);
    using var caller = new CancellationTokenSource();

    await dispatcher.LocalInvokeAsync(new DtCommand(id), new DispatchOptions { CancellationToken = caller.Token });
    await probe.Started.Task.WaitAsync(cancellationToken);
    await caller.CancelAsync();
    probe.Release.SetResult();

    await Assert.That(await probe.FinishedCanceled.Task.WaitAsync(cancellationToken)).IsFalse()
      .Because("the caller's token ends with the call; a detached stage the call started runs until the host stops");
  }
}
