// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Component.Tests.Generated;
using Whizbang.Core.Component.Tests.SelfAddressed;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// #3412: the dispatcher answers how it addresses an event only its publisher acts on, so a schedule's occurrence, which
/// the temporal engine writes and the dispatcher never sees, is sent to the same destination and target as the event
/// would be when published.
/// </summary>
/// <docs>fundamentals/messaging/directed-messages#self-addressed-events</docs>
/// <code-under-test>src/Whizbang.Core/Dispatcher.SelfAddress.cs</code-under-test>
public class SelfAddressResolverComponentTests {
  [Test]
  public async Task TheDispatcher_AddressesAnEventToItself_AsItAddressesASelfAddressedEventItPublishesAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox, "service-a");
    var dispatcher = provider.GetRequiredService<IDispatcher>();

    var address = ((ISelfAddressResolver)dispatcher).ResolveSelfAddress(typeof(SaTriggerEvent));
    await dispatcher.AsSystem().ForAllTenants().PublishAsync(new SaTriggerEvent(Guid.CreateVersion7()));

    var published = outbox.QueuedOf(typeof(SaTriggerEvent)).Single();
    await Assert.That(address.HasValue).IsTrue();
    await Assert.That(address!.Value.Target).IsEqualTo(published.Envelope.Target).Because("the target the published event's envelope names");
    await Assert.That(address!.Value.Target).IsEqualTo("service-a");
    await Assert.That(address!.Value.Destination).IsEqualTo(published.Destination).Because("the destination the published event is stored with");
    await Assert.That(string.IsNullOrEmpty(address!.Value.Destination)).IsFalse();
  }

  [Test]
  public async Task ADispatcher_OfAServiceThatDoesNotKnowItsName_HasNoAddressAsync() {
    await using var provider = _buildProvider(new PolicyRecordingOutbox(), ServiceInstanceInfo.Unknown.ServiceName);

    var address = ((ISelfAddressResolver)provider.GetRequiredService<IDispatcher>()).ResolveSelfAddress(typeof(SaTriggerEvent));

    await Assert.That(address.HasValue).IsFalse().Because("an event it publishes stays a broadcast, so there is no target to address");
  }

  [Test]
  public async Task AskedAboutNoType_ThrowsAsync() {
    await using var provider = _buildProvider(new PolicyRecordingOutbox(), "service-a");
    var resolver = (ISelfAddressResolver)provider.GetRequiredService<IDispatcher>();

    await Assert.That(() => resolver.ResolveSelfAddress(null!)).Throws<ArgumentNullException>();
  }

  private static ServiceProvider _buildProvider(PolicyRecordingOutbox outbox, string serviceName) {
    var services = new ServiceCollection();
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), serviceName, "host-a", 1));
    services.AddScoped<IWorkCoordinatorStrategy>(_ => outbox);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer());
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider();
  }
}
