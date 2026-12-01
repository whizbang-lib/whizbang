// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Component.Tests.Generated;
using Whizbang.Core.Component.Tests.PolicyBehavior;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Routing;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// #2712 on the REAL generated dispatcher: in ReadOnly a new command is refused with
/// <see cref="CapabilityDeniedException"/> and its receptor never runs; events still flow; when the mode loosens the
/// same dispatcher accepts commands again.
/// </summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/OperatingModeCommandAcceptance.cs</code-under-test>
/// <docs>operations/operating-mode/framework-behavior#commands</docs>
[Category("OperatingMode")]
public class OperatingModeCommandAcceptanceComponentTests {
  [Test]
  public async Task ReadOnly_RefusesNewCommands_ReadsServe_HeldWorkIsKeptAsync() {
    var configuration = new ConfigurationManager { ["Whizbang:OperatingMode"] = "ReadOnly" };
    var outbox = new PolicyRecordingOutbox();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer, PolicyContextKeepingEnvelopeSerializer>();
    services.Configure<RoutingOptions>(options => options.OwnDomains("Whizbang.Core.Component.Tests.PolicyBehavior.Owned"));
    services.AddScoped<IWorkCoordinatorStrategy>(_ => outbox);
    services.AddWhizbangOperatingState();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    await using var provider = services.BuildServiceProvider();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var refusedCommand = new PbUnownedCommand(Guid.CreateVersion7());

    var refused = await Assert.That(async () => await dispatcher.SendAsync(refusedCommand)).ThrowsExactly<CapabilityDeniedException>();

    await Assert.That(refused!.Capability).IsEqualTo(OperatingCapabilities.COMMANDS_ACCEPT);
    await Assert.That(PolicyProbe.Count(nameof(PbUnownedCommandReceptor), refusedCommand.Id)).IsEqualTo(0);
    await Assert.That(outbox.QueuedOf(typeof(PbUnownedCommand))).IsEmpty();

    // Events are not commands: they still flow.
    var published = new PbEvent(Guid.CreateVersion7());
    await dispatcher.PublishAsync(published);
    await Assert.That(PolicyProbe.Count(nameof(PbEventReceptor), published.Id)).IsEqualTo(1);

    // Loosened, the same dispatcher accepts commands again.
    var state = provider.GetRequiredService<IOperatingState>();
    var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    state.Changed += _ => changed.TrySetResult();
    configuration["Whizbang:OperatingMode"] = "Normal";
    ((IConfigurationRoot)configuration).Reload();
    await changed.Task;
    var accepted = new PbUnownedCommand(Guid.CreateVersion7());
    _ = await dispatcher.SendAsync(accepted);
    await Assert.That(PolicyProbe.Count(nameof(PbUnownedCommandReceptor), accepted.Id)).IsEqualTo(1);
  }
}
