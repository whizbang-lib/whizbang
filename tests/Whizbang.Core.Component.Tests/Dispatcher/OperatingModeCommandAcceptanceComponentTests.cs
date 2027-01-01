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
    await Assert.That(refused.Message).Contains("in operating mode ReadOnly: configured").And.Contains("Reads still serve");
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

    // #2988: disconnected from its datastore, it refuses them with the reason, until the datastore answers again.
    var engine = provider.GetRequiredService<OperatingStateEngine>();
    _ = await engine.ApplyDatastoreAsync(
      new DatastoreCondition(false, true, DatastoreFailureReasons.CONNECTION_REFUSED, DateTimeOffset.UnixEpoch), CancellationToken.None);
    var disconnected = await Assert.That(async () => await dispatcher.SendAsync(new PbUnownedCommand(Guid.CreateVersion7())))
      .ThrowsExactly<CapabilityDeniedException>();
    await Assert.That(disconnected!.Message).Contains("in operating mode Disconnected").And.Contains("connection_refused")
      .And.Contains("once its datastore answers").And.DoesNotContain("Reads still serve");
    _ = await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None);
    _ = await dispatcher.SendAsync(new PbUnownedCommand(Guid.CreateVersion7()));
  }

  /// <summary>An application's own policy may refuse a command the same way where no operating state is registered.</summary>
  [Test]
  public async Task ACommandRefusedByAnApplicationsOwnPolicy_WithNoOperatingState_StillSaysSoAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<IEnvelopeSerializer, PolicyContextKeepingEnvelopeSerializer>();
    services.AddScoped<IWorkCoordinatorStrategy>(_ => new PolicyRecordingOutbox());
    services.AddSingleton<Whizbang.Core.Dispatch.Policy.IDispatchPolicyHook>(new RefusingHook());
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetService<IOperatingState>()).IsNull();

    var refused = await Assert.That(async () => await provider.GetRequiredService<IDispatcher>().SendAsync(new PbUnownedCommand(Guid.CreateVersion7())))
      .ThrowsExactly<CapabilityDeniedException>();

    await Assert.That(refused!.Message).Contains("(whizbang.commands.accept is not allowed). Reads still serve");
  }

  private sealed class RefusingHook : Whizbang.Core.Dispatch.Policy.IDispatchPolicyHook {
    public int Order => 0;
    public Whizbang.Core.Dispatch.Policy.DispatchDecision Decide(Whizbang.Core.Dispatch.Policy.DispatchPolicy policy,
        in Whizbang.Core.Dispatch.Policy.DispatchSituation situation, in Whizbang.Core.Dispatch.Policy.DispatchDecision proposed) =>
      Whizbang.Core.Dispatch.Policy.DispatchDecision.Rejected(
        Whizbang.Core.Dispatch.Policy.DispatchRejection.CommandsNotAccepted, proposed.Reason);
  }
}
