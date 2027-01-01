// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace WbRuntimeCmd.Scheduling.Commands {
  /// <summary>A command handled only through a receptor registered at startup, never at compile time.</summary>
  public sealed record CancelReminder(Guid Id) : Whizbang.Core.ICommand;

  /// <summary>A second command, so two declarations are two subscriptions.</summary>
  public sealed record RescheduleReminder(Guid Id) : Whizbang.Core.ICommand;
}

namespace Whizbang.Core.Tests.Routing {
  /// <summary>
  /// A command handled by a receptor a library registers at startup is subscribed exactly as one a generated receptor
  /// handles (#2694): it joins the handled-message enumeration the inbox strategy and the topology manifest read.
  /// Before, such a command was routed to its namespace's inbox and nothing on the handling host received it.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Routing/RuntimeCommandSubscription.cs</code-under-test>
  /// <code-under-test>src/Whizbang.Core/Routing/TransportSubscriptionBuilder.cs</code-under-test>
  public class RuntimeCommandSubscriptionTests {

    /// <summary>
    /// Each declared command is added as a handled command, in the display form and lowercase contract namespace a
    /// generated receptor's entry has; one a generated receptor already handles is not added twice.
    /// </summary>
    [Test]
    public async Task WithRuntimeCommands_AddsEachDeclaredCommandAsAHandledCommand_OnceAsync() {
      HandledMessageInfo generated = new("WbRuntimeCmd.Scheduling.Commands.RescheduleReminder", "wbruntimecmd.scheduling.commands", MessageKind.Command);

      var merged = RuntimeCommandSubscriptionExtensions.WithRuntimeCommands([generated], [
        new RuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.CancelReminder>(),
        new RuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.RescheduleReminder>(),
      ]);

      await Assert.That(merged).IsEquivalentTo([
        generated,
        new HandledMessageInfo("WbRuntimeCmd.Scheduling.Commands.CancelReminder", "wbruntimecmd.scheduling.commands", MessageKind.Command),
      ]);
      await Assert.That(() => RuntimeCommandSubscriptionExtensions.WithRuntimeCommands(null!, [])).ThrowsExactly<ArgumentNullException>();
      await Assert.That(() => RuntimeCommandSubscriptionExtensions.WithRuntimeCommands([], null!)).ThrowsExactly<ArgumentNullException>();
    }

    /// <summary>Declaring one command twice registers one subscription; two commands are two.</summary>
    [Test]
    public async Task AddRuntimeCommandSubscription_CalledTwiceForOneCommand_RegistersItOnceAsync() {
      var services = new ServiceCollection();

      services.AddRuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.CancelReminder>();
      services.AddRuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.CancelReminder>();
      services.AddRuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.RescheduleReminder>();
      await using var provider = services.BuildServiceProvider();

      var declared = provider.GetServices<IRuntimeCommandSubscription>().Select(s => s.CommandType).ToList();
      await Assert.That(declared).IsEquivalentTo([typeof(WbRuntimeCmd.Scheduling.Commands.CancelReminder), typeof(WbRuntimeCmd.Scheduling.Commands.RescheduleReminder)]);
      await Assert.That(() => RuntimeCommandSubscriptionExtensions.AddRuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.CancelReminder>(null!))
        .ThrowsExactly<ArgumentNullException>();
    }

    /// <summary>
    /// A builder given runtime commands hands them to the inbox strategy with the generated ones, and the registered
    /// builder and the topology manifest both read the declarations from the container.
    /// </summary>
    [Test]
    public async Task BuildInboxDestinations_RuntimeCommand_IsInTheHandledMessagesTheStrategyReadsAsync() {
      var routingOptions = new RoutingOptions();
      var capturing = new CapturingStrategy();
      routingOptions.Inbox.UseCustom(capturing);
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton(Options.Create(routingOptions));
      services.AddSingleton(new EventSubscriptionDiscovery(Options.Create(routingOptions), new NoNamespaces()));
      services.AddRuntimeCommandSubscription<WbRuntimeCmd.Scheduling.Commands.CancelReminder>();
      services.AddTransportSubscriptionBuilder("SchedulingService");
      await using var provider = services.BuildServiceProvider();

      _ = provider.GetRequiredService<TransportSubscriptionBuilder>().BuildInboxDestinations();
      var fromBuilder = capturing.LastContext!.HandledMessages.Select(h => h.MessageTypeName).ToList();
      _ = provider.GetRequiredService<TopologyManifest>();
      var fromManifest = capturing.LastContext!.HandledMessages.Select(h => h.MessageTypeName).ToList();

      await Assert.That(fromBuilder).Contains("WbRuntimeCmd.Scheduling.Commands.CancelReminder");
      await Assert.That(fromManifest).Contains("WbRuntimeCmd.Scheduling.Commands.CancelReminder");
    }

    private sealed class CapturingStrategy : IInboxRoutingStrategy {
      public InboxSubscriptionContext? LastContext { get; private set; }

      public InboxSubscription GetSubscription(IReadOnlySet<string> ownedDomains, string serviceName, MessageKind kind) => new("captured");

      public IReadOnlyList<InboxSubscription> GetSubscriptions(InboxSubscriptionContext context) {
        LastContext = context;
        return [new InboxSubscription("captured")];
      }
    }

    private sealed class NoNamespaces : IEventNamespaceRegistry {
      public IReadOnlySet<string> GetPerspectiveEventNamespaces() => new HashSet<string>();
      public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
      public IReadOnlySet<string> GetAllEventNamespaces() => new HashSet<string>();
    }
  }
}
