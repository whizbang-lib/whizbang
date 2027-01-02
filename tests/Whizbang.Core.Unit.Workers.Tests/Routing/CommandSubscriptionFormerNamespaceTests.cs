// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using WbRenamedCmd.Orders.Commands;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

namespace WbRenamedCmd.Orders.Commands {
  /// <summary>A handled command a rename moved here from another namespace.</summary>
  public sealed record PlaceOrder(Guid Id) : Whizbang.Core.ICommand;

  /// <summary>A handled command that was never renamed.</summary>
  public sealed record CancelOrder(Guid Id) : Whizbang.Core.ICommand;

  /// <summary>A renamed command this service does not handle.</summary>
  public sealed record CountStock(Guid Id) : Whizbang.Core.ICommand;
}

namespace Whizbang.Core.Tests.Routing {
  /// <summary>
  /// A command is sent to the inbox of its namespace. When a rename moves a type, a sender not yet released since still
  /// sends to the former one, so the handler stays subscribed to it, for that command alone.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Routing/RenamedHandledMessages.cs</code-under-test>
  /// <code-under-test>src/Whizbang.Core/Routing/TransportSubscriptionBuilder.cs</code-under-test>
  public class CommandSubscriptionFormerNamespaceTests {
    private const string CURRENT_INBOX = "inbox.wbrenamedcmd.orders.commands";
    private const string FORMER_INBOX = "inbox.legacy.sales";

    private static ServiceProvider _provider() {
      var options = Options.Create(new RoutingOptions());
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddSingleton(options);
      services.AddSingleton(new EventSubscriptionDiscovery(options, new NoNamespaces()));
      services.AddSingleton<IReceptorRegistryQuery>(new Handles(typeof(PlaceOrder), typeof(CancelOrder)));
      services.AddSingleton<IMessageTypeCatalog>(new Catalog(
        _entry(typeof(PlaceOrder), "Legacy.Sales.SubmitOrder"), _entry(typeof(CancelOrder)), _entry(typeof(CountStock), "Legacy.Stock.TallyStock")));
      services.AddTransportSubscriptionBuilder("OrderService");
      return services.BuildServiceProvider();
    }

    [Test]
    public async Task BuildInboxDestinations_AHandledCommandsFormerInbox_IsSubscribedForThatCommandAloneAsync() {
      await using var provider = _provider();

      var inboxes = provider.GetRequiredService<TransportSubscriptionBuilder>().BuildInboxDestinations()
        .ToDictionary(d => d.Address, d => d.RoutingKey);

      await Assert.That(inboxes.Keys).Contains(CURRENT_INBOX);
      await Assert.That(inboxes.Keys).Contains(FORMER_INBOX);
      await Assert.That(inboxes[FORMER_INBOX]).IsEqualTo("legacy.sales.submitorder");
      await Assert.That(inboxes.Keys).DoesNotContain("inbox.legacy.stock").Because("this service does not handle that command");
    }

    [Test]
    public async Task TopologyManifest_ProvisionsTheFormerInboxTooAsync() {
      await using var provider = _provider();

      var manifest = provider.GetRequiredService<TopologyManifest>();

      await Assert.That(manifest.Subscriptions.Select(s => s.Topic)).Contains(FORMER_INBOX);
    }

    /// <summary>A type that had no namespace has no inbox of one: its former name is still handled, under no namespace.</summary>
    [Test]
    public async Task WithFormerNames_AFormerNameWithoutANamespace_IsHandledUnderNoNamespaceAsync() {
      var handled = new Handles(typeof(CancelOrder)).GetHandledMessages();

      var all = RenamedHandledMessages.WithFormerNames(handled, new Catalog(_entry(typeof(CancelOrder), "AbortOrder", "Legacy.Sales.VoidOrder")));

      await Assert.That(all).IsEquivalentTo([
        handled[0],
        handled[0] with { MessageTypeName = "AbortOrder", ContractNamespace = string.Empty },
        handled[0] with { MessageTypeName = "Legacy.Sales.VoidOrder", ContractNamespace = "legacy.sales" },
      ]);
    }

    private static MessageTypeCatalogEntry _entry(Type type, params string[] formerNames) =>
      new(type, TypeNameFormatter.GetFullName(TypeNameFormatter.Format(type)), "command", null) { FormerNames = formerNames };

    private sealed class Handles(params Type[] commands) : IReceptorRegistryQuery {
      public bool HasReceptors(LifecycleStage stage, string messageType) => true;
      public bool HasInboxHandler(string messageType) => true;
      public bool HasAnyConsumer(string messageType) => true;
      public IReadOnlyList<HandledMessageInfo> GetHandledMessages() =>
        [.. commands.Select(c => new HandledMessageInfo(c.FullName!, c.Namespace!.ToLowerInvariant(), MessageKind.Command))];
    }

    private sealed class Catalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
      public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
    }

    private sealed class NoNamespaces : IEventNamespaceRegistry {
      public IReadOnlySet<string> GetPerspectiveEventNamespaces() => new HashSet<string>();
      public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
      public IReadOnlySet<string> GetAllEventNamespaces() => new HashSet<string>();
    }
  }
}
