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
/// #3078, against the REAL generated dispatcher: an event that only its publisher acts on
/// (<see cref="ISelfAddressedEvent"/>, such as a saga's watchdog tick or reclaim trigger) is written to the outbox
/// addressed to the publishing service, so another service that receives it from a shared topic stores it settled as a
/// directed message (#1720) and never appends or dispatches it. An ordinary event stays a broadcast.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <docs>fundamentals/messaging/directed-messages#self-addressed-events</docs>
public class SelfAddressedEventComponentTests {
  [Test]
  public async Task ASelfAddressedEvent_IsWrittenAddressedToThePublishingServiceAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox, "service-a");

    await provider.GetRequiredService<IDispatcher>().AsSystem().ForAllTenants().PublishAsync(new SaTriggerEvent(Guid.CreateVersion7()));

    var written = outbox.QueuedOf(typeof(SaTriggerEvent)).Single();
    await Assert.That(written.Envelope.Target).IsEqualTo("service-a")
      .Because("only the service that published it acts on it, so every other service stores it settled on receipt");
  }

  [Test]
  public async Task AnOrdinaryEvent_StaysABroadcastAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox, "service-a");

    await provider.GetRequiredService<IDispatcher>().AsSystem().ForAllTenants().PublishAsync(new SaBroadcastEvent(Guid.CreateVersion7()));

    await Assert.That(outbox.QueuedOf(typeof(SaBroadcastEvent)).Single().Envelope.Target).IsNull();
  }

  [Test]
  public async Task ASelfAddressedEvent_OfAServiceThatDoesNotKnowItsName_StaysABroadcastAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox, ServiceInstanceInfo.Unknown.ServiceName);

    await provider.GetRequiredService<IDispatcher>().AsSystem().ForAllTenants().PublishAsync(new SaTriggerEvent(Guid.CreateVersion7()));

    await Assert.That(outbox.QueuedOf(typeof(SaTriggerEvent)).Single().Envelope.Target).IsNull()
      .Because("a target the publisher cannot name would make every receiver, itself included, discard it");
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
