// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tags;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.Tests.Observability;

namespace Whizbang.Core.Tests.Tags;

/// <summary>
/// The tag hook instruments of <c>Whizbang.Lifecycle</c> are recorded by the tag processor (#3500): each hook it
/// invokes is counted and timed, a hook that throws is counted as an error, and the whole pass over a tagged message
/// is timed once. Each test runs the processor and reads the measurement through a listener, by name, unit and tags.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Tags/MessageTagProcessor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/LifecycleMetrics.cs</code-under-test>
[Category("Core")]
[Category("Tags")]
[NotInParallel("TagRegistry")]
public class MessageTagProcessorMetricsTests {
  // Clearing the process-global tag registries removes the generated ones too; put them back for the tests after this.
  [After(Test)]
  public void RestoreGeneratedTagRegistries() => GeneratedRegistrations.RestoreTags();

  [Test]
  public async Task HookThatRuns_IsCountedAndTimed_TaggedByHookTypeAndStageAsync() {
    using var fx = new Fixture(new CountingHook());

    await fx.Processor.ProcessTagsAsync(new MeteredMessage("1"), typeof(MeteredMessage), LifecycleStage.AfterReceptorCompletion);

    var invocations = fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.invocations").Where(static m => m.Value != 0).ToList();
    await Assert.That(invocations.Count).IsEqualTo(1);
    await Assert.That(invocations[0].Value).IsEqualTo(1d);
    await Assert.That(invocations[0].Tags).IsEquivalentTo(_hookTags(nameof(CountingHook)));
    var durations = fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.duration");
    await Assert.That(durations.Count).IsEqualTo(1);
    await Assert.That(durations[0].Value).IsGreaterThanOrEqualTo(0d);
    await Assert.That(durations[0].Tags).IsEquivalentTo(_hookTags(nameof(CountingHook)));
    await Assert.That(fx.Lifecycle.TagHookDuration.Unit).IsEqualTo("ms");
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.errors").Where(static m => m.Value != 0)).IsEmpty();
  }

  [Test]
  public async Task TaggedMessage_ItsWholePassIsTimedOnce_TaggedByStageAndMessageTypeAsync() {
    using var fx = new Fixture(new CountingHook());

    await fx.Processor.ProcessTagsAsync(new MeteredMessage("1"), typeof(MeteredMessage), LifecycleStage.AfterReceptorCompletion);

    var passes = fx.Metrics.GetByName("whizbang.lifecycle.tag_processing.duration");
    await Assert.That(passes.Count).IsEqualTo(1);
    await Assert.That(passes[0].Value).IsGreaterThanOrEqualTo(0d);
    await Assert.That(passes[0].Tags).IsEquivalentTo(new Dictionary<string, string> {
      ["stage"] = nameof(LifecycleStage.AfterReceptorCompletion),
      ["message_type"] = nameof(MeteredMessage),
    });
    await Assert.That(fx.Lifecycle.TagProcessingDuration.Unit).IsEqualTo("ms");
  }

  /// <summary>A message with no tags is not a pass: nothing is timed, so the path every untagged message takes records nothing.</summary>
  [Test]
  public async Task UntaggedMessage_RecordsNothingAsync() {
    using var fx = new Fixture(new CountingHook());

    await fx.Processor.ProcessTagsAsync(new UntaggedMessage(), typeof(UntaggedMessage), LifecycleStage.AfterReceptorCompletion);

    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_processing.duration")).IsEmpty();
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.duration")).IsEmpty();
  }

  [Test]
  public async Task HookThatThrows_IsCountedAsAnError_TimedAndRethrownAsync() {
    using var fx = new Fixture(new ThrowingHook());

    await Assert.That(async () => await fx.Processor.ProcessTagsAsync(
      new MeteredMessage("1"), typeof(MeteredMessage), LifecycleStage.AfterReceptorCompletion)).ThrowsExactly<TimeoutException>();

    var errors = fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.errors").Where(static m => m.Value != 0).ToList();
    await Assert.That(errors.Count).IsEqualTo(1);
    await Assert.That(errors[0].Value).IsEqualTo(1d);
    var expected = _hookTags(nameof(ThrowingHook));
    expected["error_type"] = nameof(TimeoutException);
    await Assert.That(errors[0].Tags).IsEquivalentTo(expected);
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.invocations").Where(static m => m.Value != 0).Sum(static m => m.Value))
      .IsEqualTo(1d).Because("a hook that threw was still invoked");
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.duration").Count).IsEqualTo(1);
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_processing.duration").Count).IsEqualTo(1)
      .Because("a pass that a hook ended is still a pass, and its time is recorded");
  }

  /// <summary>A hook invoked for a context the caller built (<c>ProcessAsync</c>) is counted and timed the same way.</summary>
  [Test]
  public async Task HookInvokedForACallersContext_IsCountedAndTimedAsync() {
    using var fx = new Fixture(new CountingHook());
    var context = new TagContext<SignalTagAttribute> {
      Attribute = new SignalTagAttribute { Tag = "metered" },
      Message = new MeteredMessage("1"),
      MessageType = typeof(MeteredMessage),
      Payload = JsonSerializer.SerializeToElement(new { OrderId = "1" }),
      Stage = LifecycleStage.PostInboxInline,
    };

    await fx.Processor.ProcessAsync(context, CancellationToken.None);

    var invocations = fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.invocations").Where(static m => m.Value != 0).ToList();
    await Assert.That(invocations.Count).IsEqualTo(1);
    await Assert.That(invocations[0].Tags).IsEquivalentTo(new Dictionary<string, string> {
      ["hook_type"] = nameof(CountingHook),
      ["stage"] = nameof(LifecycleStage.PostInboxInline),
    });
    await Assert.That(fx.Metrics.GetByName("whizbang.lifecycle.tag_hook.duration").Count).IsEqualTo(1);
  }

  /// <summary>A processor with no metrics runs its hooks as before.</summary>
  [Test]
  public async Task NoMetrics_TheHookStillRunsAsync() {
    Whizbang.Core.Registry.AssemblyRegistry<IMessageTagRegistry>.ClearForTesting();
    MessageTagRegistry.Register(new MeteredRegistry(), priority: 100);
    var hook = new CountingHook();
    var options = new TagOptions();
    options.UseHook<SignalTagAttribute, CountingHook>();
    var processor = new MessageTagProcessor(options, type => type == typeof(CountingHook) ? hook : null);

    await processor.ProcessTagsAsync(new MeteredMessage("1"), typeof(MeteredMessage), LifecycleStage.AfterReceptorCompletion);

    await Assert.That(hook.Invoked).IsEqualTo(1);
  }

  /// <summary>
  /// The processor the library registers is given the host's lifecycle metrics, so a host that registers metrics gets
  /// the tag hook instruments without wiring anything.
  /// </summary>
  [Test]
  public async Task RegisteredProcessor_RecordsOnTheHostsLifecycleMetricsAsync() {
    Whizbang.Core.Registry.AssemblyRegistry<IMessageTagRegistry>.ClearForTesting();
    MessageTagRegistry.Register(new MeteredRegistry(), priority: 100);
    var services = new ServiceCollection();
    services.AddMetrics();
    _ = services.AddWhizbang(options => options.Tags.UseHook<SignalTagAttribute, CountingHook>());
    await using var provider = services.BuildServiceProvider();
    var lifecycle = provider.GetRequiredService<LifecycleMetrics>();
    using var metrics = new MetricAssertionHelper(lifecycle.TagHookInvocations.Meter);

    await provider.GetRequiredService<IMessageTagProcessor>()
      .ProcessTagsAsync(new MeteredMessage("1"), typeof(MeteredMessage), LifecycleStage.AfterReceptorCompletion);

    await Assert.That(metrics.GetByName("whizbang.lifecycle.tag_hook.invocations").Where(static m => m.Value != 0).Sum(static m => m.Value))
      .IsEqualTo(1d);
  }

  private static Dictionary<string, string> _hookTags(string hookType) => new() {
    ["hook_type"] = hookType,
    ["stage"] = nameof(LifecycleStage.AfterReceptorCompletion),
  };

  public sealed record MeteredMessage(string OrderId);

  public sealed record UntaggedMessage;

  public sealed class CountingHook : IMessageTagHook<SignalTagAttribute> {
    public int Invoked { get; private set; }

    public ValueTask<JsonElement?> OnTaggedMessageAsync(TagContext<SignalTagAttribute> context, CancellationToken ct) {
      Invoked++;
      return ValueTask.FromResult<JsonElement?>(null);
    }
  }

  public sealed class ThrowingHook : IMessageTagHook<SignalTagAttribute> {
    public ValueTask<JsonElement?> OnTaggedMessageAsync(TagContext<SignalTagAttribute> context, CancellationToken ct) =>
      throw new TimeoutException("the hook's downstream call timed out");
  }

  private sealed class MeteredRegistry : IMessageTagRegistry {
    private static readonly MessageTagRegistration _registration = new() {
      MessageType = typeof(MeteredMessage),
      AttributeType = typeof(SignalTagAttribute),
      Tag = "metered",
      PayloadBuilder = static msg => JsonSerializer.SerializeToElement(new { ((MeteredMessage)msg).OrderId }),
      AttributeFactory = static () => new SignalTagAttribute { Tag = "metered" },
    };

    public IEnumerable<MessageTagRegistration> GetTagsFor(Type messageType) =>
      messageType == typeof(MeteredMessage) ? [_registration] : [];
  }

  /// <summary>A processor over a hook of the test's own and a meter of its own.</summary>
  private sealed class Fixture : IDisposable {
    private readonly TestMeterFactory _meters = new();

    public Fixture(object hook) {
      Whizbang.Core.Registry.AssemblyRegistry<IMessageTagRegistry>.ClearForTesting();
      MessageTagRegistry.Register(new MeteredRegistry(), priority: 100);
      Lifecycle = new LifecycleMetrics(new WhizbangMetrics(_meters));
      Metrics = new MetricAssertionHelper([.. _meters.CreatedMeters]);
      var options = new TagOptions();
      if (hook is CountingHook) {
        options.UseHook<SignalTagAttribute, CountingHook>();
      } else {
        options.UseHook<SignalTagAttribute, ThrowingHook>();
      }
      Processor = new MessageTagProcessor(options, NullLogger.Instance, type => type == hook.GetType() ? hook : null, scopeFactory: null, Lifecycle);
    }

    public MessageTagProcessor Processor { get; }

    public LifecycleMetrics Lifecycle { get; }

    public MetricAssertionHelper Metrics { get; }

    public void Dispose() {
      Metrics.Dispose();
      _meters.Dispose();
    }
  }
}
