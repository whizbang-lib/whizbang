// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Component.Tests.Generated;
using Whizbang.Core.Component.Tests.LocalDispatchSecurity;
using Whizbang.Core.Component.Tests.RemoteSendSecurity;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Exceptions;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// #3079, against the REAL generated dispatcher: a send handled nowhere locally, with no caller context, under a security
/// policy that requires one (<see cref="MessageSecurityOptions.AllowAnonymous"/> = false), is refused at the caller,
/// before anything is written, because every receiver would refuse it for the missing context. A send that is also
/// handled here keeps #1419's behavior, and the receiver catches its copy. Apps whose receivers read a context from the
/// payload opt out with <see cref="MessageSecurityOptions.RefuseRemoteSendsWithoutContext"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <docs>fundamentals/security/message-security#remote-sends</docs>
[NotInParallel("LocalDispatchSecurity")]
public class RemoteSendSecurityComponentTests {
  [Before(Test)]
  public void ClearTheCallerContext() {
    ScopeContextAccessor.CurrentContext = null;
    ScopeContextAccessor.CurrentInitiatingContext = null;
  }

  [Test]
  public async Task ARemoteOnlySend_WithoutACallerContext_IsRefusedBeforeAnythingIsWrittenAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox);
    var dispatcher = provider.GetRequiredService<IDispatcher>();

    var refusal = await Assert.That(async () => await dispatcher.SendAsync(new RsRemoteCommand(Guid.CreateVersion7())))
      .Throws<SecurityContextRequiredException>();

    await Assert.That(refusal!.MessageType).IsEqualTo(typeof(RsRemoteCommand));
    await Assert.That(refusal.Message).Contains(nameof(RsRemoteCommand)).And.Contains("security policy requires");
    await Assert.That(outbox.QueuedOf(typeof(RsRemoteCommand))).IsEmpty()
      .Because("the refusal comes before anything is written, so no receiver is sent a message it would refuse");
  }

  [Test]
  public async Task ARemoteOnlySend_WithACallerContext_IsSentAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox);

    await provider.GetRequiredService<IDispatcher>().AsSystem().ForTenant("tenant-remote-send").SendAsync(new RsRemoteCommand(Guid.CreateVersion7()));

    await Assert.That(outbox.QueuedOf(typeof(RsRemoteCommand)).Count).IsEqualTo(1);
  }

  public enum Allowed {
    OptedOut,
    AnonymousAllowed,
    NoSecurityRegistered,
    DeclaredExempt,
    ControlPlane,
  }

  [Test]
  [MatrixDataSource]
  public async Task ARemoteOnlySend_WithoutACallerContext_IsSent_WhenNothingRequiresAContextAsync([Matrix] Allowed allowed) {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox,
      security: allowed != Allowed.NoSecurityRegistered,
      configure: options => {
        options.RefuseRemoteSendsWithoutContext = allowed != Allowed.OptedOut;
        options.AllowAnonymous = allowed == Allowed.AnonymousAllowed;
        options.ExemptMessageTypes.Add(typeof(RsExemptRemoteCommand));
      });
    var dispatcher = provider.GetRequiredService<IDispatcher>();

    switch (allowed) {
      case Allowed.DeclaredExempt: await dispatcher.SendAsync(new RsExemptRemoteCommand(Guid.CreateVersion7())); break;
      case Allowed.ControlPlane: await dispatcher.SendAsync(new RsControlPlaneRemoteCommand(Guid.CreateVersion7())); break;
      default: await dispatcher.SendAsync(new RsRemoteCommand(Guid.CreateVersion7())); break;
    }

    var sent = outbox.QueuedOf(typeof(RsRemoteCommand)).Count + outbox.QueuedOf(typeof(RsExemptRemoteCommand)).Count
      + outbox.QueuedOf(typeof(RsControlPlaneRemoteCommand)).Count;
    await Assert.That(sent).IsEqualTo(1).Because($"{allowed}: no receiver refuses it for a missing context");
  }

  [Test]
  public async Task ASendAlsoHandledHere_WithoutACallerContext_KeepsRunningLocally_AndWritesItsCopyAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox);
    var id = Guid.CreateVersion7();

    await provider.GetRequiredService<IDispatcher>().SendAsync(new SlCommand(id));

    await Assert.That(LocalSecurityProbe.HandledCount(id)).IsEqualTo(1)
      .Because("#1419: an in-process dispatch runs without a caller context; its copy's receivers refuse it themselves");
  }

  [Test]
  public async Task ASendRoutedToTheOutboxOnly_OfAMessageWithALocalHandler_IsRefusedToo_AndItsHandlerDoesNotRunAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox);
    var id = Guid.CreateVersion7();

    await Assert.That(async () => await provider.GetRequiredService<IDispatcher>().SendAsync(Route.Outbox(new SlCommand(id))))
      .Throws<SecurityContextRequiredException>();

    await Assert.That(LocalSecurityProbe.HandledCount(id)).IsEqualTo(0).Because("routed away from here, it is handled nowhere locally");
    await Assert.That(outbox.QueuedOf(typeof(SlCommand))).IsEmpty();
  }

  [Test]
  public async Task AScheduledSendAlsoHandledHere_WithoutACallerContext_IsWrittenAsBeforeAsync() {
    var outbox = new PolicyRecordingOutbox();
    await using var provider = _buildProvider(outbox);

    await provider.GetRequiredService<IDispatcher>().SendAsync(new SlCommand(Guid.CreateVersion7()),
      new DispatchOptions { ScheduledFor = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero) });

    await Assert.That(outbox.QueuedOf(typeof(SlCommand)).Count).IsEqualTo(1)
      .Because("its local handler runs when the scheduled copy comes back, so it is handled here and keeps #1419's behavior");
  }

  private static ServiceProvider _buildProvider(
      PolicyRecordingOutbox outbox, bool security = true, Action<MessageSecurityOptions>? configure = null) {
    var services = new ServiceCollection();
    if (security) {
      services.AddWhizbangMessageSecurity(configure);
    }
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped<IWorkCoordinatorStrategy>(_ => outbox);
    services.AddSingleton<IEnvelopeSerializer>(new PolicyContextKeepingEnvelopeSerializer());
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider();
  }
}
