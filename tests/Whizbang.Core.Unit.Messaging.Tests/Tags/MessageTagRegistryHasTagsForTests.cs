// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Unit.Messaging.Tests.Generated;

namespace Whizbang.Core.Tests.Tags;

/// <summary>
/// Tests for <see cref="MessageTagRegistry.HasTagsFor"/> caching, invalidation on dynamic
/// registration, and end-to-end dispatch behavior with the default <see cref="MessageTagProcessor"/>.
/// </summary>
[Category("Core")]
[Category("Tags")]
[NotInParallel("TagRegistry")]
public class MessageTagRegistryHasTagsForTests {
  private sealed record UntaggedProbeCommand(Guid Id);
  private sealed record DynamicallyTaggedProbeCommand(Guid Id);

  public sealed record DefaultProcessorTaggedVoidCommand(Guid Id);

  public sealed class DefaultProcessorTaggedVoidCommandReceptor : IReceptor<DefaultProcessorTaggedVoidCommand> {
    public ValueTask HandleAsync(DefaultProcessorTaggedVoidCommand message, CancellationToken cancellationToken = default) =>
      ValueTask.CompletedTask;
  }

  private sealed class DynamicProbeTagRegistry : IMessageTagRegistry {
    public IEnumerable<MessageTagRegistration> GetTagsFor(Type messageType) {
      if (messageType == typeof(DynamicallyTaggedProbeCommand)) {
        yield return new MessageTagRegistration {
          MessageType = typeof(DynamicallyTaggedProbeCommand),
          AttributeType = typeof(SignalTagAttribute),
          Tag = "dynamic-probe",
          PayloadBuilder = _ => JsonSerializer.SerializeToElement(new { }),
          AttributeFactory = () => new SignalTagAttribute { Tag = "dynamic-probe" }
        };
      }
    }
  }

  private sealed class RecordingSignalHook : IMessageTagHook<SignalTagAttribute> {
    public List<(object Message, LifecycleStage Stage)> Invocations { get; } = [];

    public ValueTask<JsonElement?> OnTaggedMessageAsync(
        TagContext<SignalTagAttribute> context,
        CancellationToken ct) {
      Invocations.Add((context.Message, context.Stage));
      return ValueTask.FromResult<JsonElement?>(null);
    }
  }

  [Test]
  public async Task HasTagsFor_NullMessageType_ThrowsArgumentNullExceptionAsync() {
    await Assert.That(() => MessageTagRegistry.HasTagsFor(null!))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task HasTagsFor_UntaggedType_ReturnsFalseOnInitialAndCachedLookupsAsync() {
    var first = MessageTagRegistry.HasTagsFor(typeof(UntaggedProbeCommand));
    var second = MessageTagRegistry.HasTagsFor(typeof(UntaggedProbeCommand));

    await Assert.That(first).IsFalse();
    await Assert.That(second).IsFalse();
  }

  [Test]
  public async Task HasTagsFor_DynamicRegistration_InvalidatesCacheAndReturnsTrueAsync() {
    var beforeRegister = MessageTagRegistry.HasTagsFor(typeof(DynamicallyTaggedProbeCommand));
    await Assert.That(beforeRegister).IsFalse();

    MessageTagRegistry.Register(new DynamicProbeTagRegistry(), priority: 999);

    var afterRegisterFirst = MessageTagRegistry.HasTagsFor(typeof(DynamicallyTaggedProbeCommand));
    var afterRegisterCached = MessageTagRegistry.HasTagsFor(typeof(DynamicallyTaggedProbeCommand));

    await Assert.That(afterRegisterFirst).IsTrue();
    await Assert.That(afterRegisterCached).IsTrue();
  }

  [Test]
  public async Task LocalInvokeAsync_Void_WithDefaultMessageTagProcessorAndTaggedMessage_InvokesHookAsync() {
    MessageTagRegistry.Register(new TaggedVoidCommandRegistry(), priority: 999);
    var hook = new RecordingSignalHook();
    var services = new ServiceCollection();
    services.AddWhizbangMessageSecurity(options =>
      options.ExemptMessageTypes.Add(typeof(DefaultProcessorTaggedVoidCommand)));
    services.AddWhizbang(options => options.Tags.UseHook<SignalTagAttribute, RecordingSignalHook>());
    services.AddSingleton(hook);
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
      new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();

    await using var sp = services.BuildServiceProvider();
    sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>()?.MarkReady();
    var dispatcher = sp.GetRequiredService<IDispatcher>();
    var command = new DefaultProcessorTaggedVoidCommand(Guid.CreateVersion7());

    await dispatcher.LocalInvokeAsync((object)command);

    var afterReceptor = hook.Invocations
      .Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion)
      .ToList();
    await Assert.That(afterReceptor.Count).IsEqualTo(1);
    await Assert.That(afterReceptor[0].Message).IsEqualTo(command);
  }

  private sealed class TaggedVoidCommandRegistry : IMessageTagRegistry {
    public IEnumerable<MessageTagRegistration> GetTagsFor(Type messageType) {
      if (messageType == typeof(DefaultProcessorTaggedVoidCommand)) {
        yield return new MessageTagRegistration {
          MessageType = typeof(DefaultProcessorTaggedVoidCommand),
          AttributeType = typeof(SignalTagAttribute),
          Tag = "default-processor-void-tagged",
          PayloadBuilder = _ => JsonSerializer.SerializeToElement(new { }),
          AttributeFactory = () => new SignalTagAttribute { Tag = "default-processor-void-tagged" }
        };
      }
    }
  }
}
