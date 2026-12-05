// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Tags;
using Whizbang.Core.Tests.Routing.ExcludedEventFixtures;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Core.Tests.Routing;

/// <summary>
/// A host that acts on a tag consumes every event carrying it, wherever the tag was declared (#2835). The receive
/// boundary keeps such an event, but the excluded-event-types check asked only the generated consumer registry, which
/// does not list a type tagged in a shared contracts assembly: the type could be excluded, and the broker would drop
/// the event the host exists to act on.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Routing/ExcludedEventTypePlanner.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Routing/HookedTagTypes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerBuilderExtensions.cs</code-under-test>
public class ExcludedEventTypeTagHookTests {
  private const string FIXTURE_TOPIC = "whizbang.core.tests.routing.excludedeventfixtures";

  static ExcludedEventTypeTagHookTests() =>
    MessageTagRegistry.Register(new ContractsTagRegistry(), priority: 100);

  [Test]
  public async Task Plan_ExcludedTypeCarriesATagThisHostHooks_FailsStartupAsync() {
    var options = new RoutingOptions().ExcludeEventType<TaggedInContractsEvent>();

    var thrown = await Assert.That(() => ExcludedEventTypePlanner.Plan(
        options, new HashSet<string>([FIXTURE_TOPIC]), new FixedConsumerRegistry(), [], null, new RecordingRoutingLogger(),
        hookedTagAttributes: new HashSet<Type> { typeof(ContractsNotifyTagAttribute) }))
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(nameof(TaggedInContractsEvent));
  }

  [Test]
  public async Task Plan_ExcludedTypeCarriesATagNoHookHereActsOn_IsExcludedAsync() {
    var options = new RoutingOptions().ExcludeEventType<TaggedInContractsEvent>();

    var plan = ExcludedEventTypePlanner.Plan(
      options, new HashSet<string>([FIXTURE_TOPIC]), new FixedConsumerRegistry(), [], null, new RecordingRoutingLogger(),
      hookedTagAttributes: new HashSet<Type> { typeof(UnrelatedTagAttribute) });

    await Assert.That(plan[FIXTURE_TOPIC]).IsEquivalentTo([EventSubject.For(typeof(TaggedInContractsEvent))])
      .Because("a tag no hook here acts on is another host's work");
  }

  [Test]
  public async Task AddTransportConsumer_HookRegisteredInCoreOptions_ExcludingTheTaggedType_FailsAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddLogging();
    services.AddWhizbang(core => core.Tags.UseHook<ContractsNotifyTagAttribute, NoOpTagHook>())
      .WithRouting(routing => routing.ExcludeEventType<TaggedInContractsEvent>())
      .AddTransportConsumer();
    services.AddSingleton<IEventNamespaceRegistry>(new FixedNamespaces(FIXTURE_TOPIC));
    services.AddSingleton<IReceptorRegistryQuery>(new NothingConsumed());
    var provider = services.BuildServiceProvider();

    var thrown = await Assert.That(() => provider.GetRequiredService<TransportConsumerOptions>())
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(nameof(TaggedInContractsEvent));
  }

  [Test]
  public async Task IsHookedTagType_NoHooks_IsFalseWithoutReadingTheRegistryAsync() {
    await Assert.That(HookedTagTypes.IsHookedTagType(
      TypeNameFormatter.Format(typeof(TaggedInContractsEvent)), new HashSet<Type>())).IsFalse();
  }

  [AttributeUsage(AttributeTargets.Class)]
  private sealed class ContractsNotifyTagAttribute : Whizbang.Core.Attributes.MessageTagAttribute;

  [AttributeUsage(AttributeTargets.Class)]
  private sealed class UnrelatedTagAttribute : Whizbang.Core.Attributes.MessageTagAttribute;

  private sealed class ContractsTagRegistry : IMessageTagRegistry {
    public IEnumerable<MessageTagRegistration> GetTagsFor(Type messageType) =>
      messageType == typeof(TaggedInContractsEvent) ? GetAllTags() : [];

    public IEnumerable<MessageTagRegistration> GetAllTags() => [
      new MessageTagRegistration {
        MessageType = typeof(TaggedInContractsEvent),
        AttributeType = typeof(ContractsNotifyTagAttribute),
        Tag = "notify",
        PayloadBuilder = static _ => default,
        AttributeFactory = static () => new ContractsNotifyTagAttribute { Tag = "notify" },
      },
    ];
  }

  private sealed class NoOpTagHook : IMessageTagHook<ContractsNotifyTagAttribute> {
    public ValueTask<System.Text.Json.JsonElement?> OnTaggedMessageAsync(
        TagContext<ContractsNotifyTagAttribute> context, CancellationToken ct) =>
      ValueTask.FromResult<System.Text.Json.JsonElement?>(null);
  }

  private sealed class FixedNamespaces(string topic) : IEventNamespaceRegistry {
    private readonly HashSet<string> _namespaces = new([topic], StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> GetPerspectiveEventNamespaces() => _namespaces;
    public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
    public IReadOnlySet<string> GetAllEventNamespaces() => _namespaces;
  }

  private sealed class NothingConsumed : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
    public IReadOnlyList<HandledMessageInfo> GetHandledMessages() => [];
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [];
  }
}
