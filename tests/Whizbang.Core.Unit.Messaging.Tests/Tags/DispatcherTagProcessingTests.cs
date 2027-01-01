// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Unit.Messaging.Tests.Generated;

namespace Whizbang.Core.Tests.Tags;

/// <summary>
/// Tests for Dispatcher integration with the message tag processing system.
/// Verifies that the Dispatcher invokes IMessageTagProcessor after successful receptor completion.
/// </summary>
public class DispatcherTagProcessingTests {
  // Test command and response
  public record TestCommand(Guid Id, string Data);
  public record TestResult(Guid Id, bool Processed);

  // Test receptor that returns a result
  public class TestCommandReceptor : IReceptor<TestCommand, TestResult> {
    public static int InvocationCount { get; private set; }
    public static TestCommand? LastCommand { get; private set; }

    public static void Reset() {
      InvocationCount = 0;
      LastCommand = null;
    }

    public ValueTask<TestResult> HandleAsync(TestCommand message, CancellationToken cancellationToken = default) {
      InvocationCount++;
      LastCommand = message;
      return ValueTask.FromResult(new TestResult(message.Id, true));
    }
  }

  // Void receptor: SendAsync reaches it since #1379, so tag processing must follow it too
  public record TestVoidCommand(Guid Id);

  public class TestVoidCommandReceptor : IReceptor<TestVoidCommand> {
    public ValueTask HandleAsync(TestVoidCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  // Spy implementation of IMessageTagProcessor to track invocations
  public class SpyMessageTagProcessor : IMessageTagProcessor {
    public int InvocationCount { get; private set; }
    public object? LastMessage { get; private set; }
    public Type? LastMessageType { get; private set; }
    public LifecycleStage? LastStage { get; private set; }
    public IScopeContext? LastScope { get; private set; }
    // The dispatcher's detached lifecycle stages run after the dispatch returns and report to this same processor, so
    // calls arrive from more than one thread: every write and read takes the lock, or a concurrent Add loses a record.
    private readonly Lock _gate = new();
    private readonly List<(object Message, Type MessageType, LifecycleStage Stage)> _invocations = [];

    /// <summary>A snapshot of every call so far, in arrival order.</summary>
    public IReadOnlyList<(object Message, Type MessageType, LifecycleStage Stage)> AllInvocations {
      get {
        lock (_gate) {
          return [.. _invocations];
        }
      }
    }

    public void Reset() {
      lock (_gate) {
        InvocationCount = 0;
        LastMessage = null;
        LastMessageType = null;
        LastStage = null;
        LastScope = null;
        _invocations.Clear();
      }
    }

    public ValueTask ProcessTagsAsync(
        object message,
        Type messageType,
        LifecycleStage stage,
        IScopeContext? scope = null,
        CancellationToken ct = default) {
      lock (_gate) {
        InvocationCount++;
        LastMessage = message;
        LastMessageType = messageType;
        LastStage = stage;
        LastScope = scope;
        _invocations.Add((message, messageType, stage));
      }
      return ValueTask.CompletedTask;
    }
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_WithTagProcessingEnabled_InvokesTagProcessorAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act
    await dispatcher.LocalInvokeAsync<TestResult>(command);

    // Assert - Dispatcher should invoke tag processor at AfterReceptorCompletion stage
    // (ReceptorInvoker also processes tags at each lifecycle stage; filter to Dispatcher-specific stage)
    var dispatcherInvocations = spyProcessor.AllInvocations
        .Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(dispatcherInvocations.Count).IsEqualTo(1);
    await Assert.That(dispatcherInvocations[0].Message).IsEqualTo(command);
    await Assert.That(dispatcherInvocations[0].MessageType).IsEqualTo(typeof(TestCommand));
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_WithTagProcessingDisabled_SkipsTagProcessorAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = false; // Disabled
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act
    await dispatcher.LocalInvokeAsync<TestResult>(command);

    // Assert - Dispatcher should NOT invoke tag processor at AfterReceptorCompletion stage
    // (ReceptorInvoker may still process tags at lifecycle stages; only check Dispatcher-specific stage)
    var dispatcherInvocations = spyProcessor.AllInvocations
        .Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(dispatcherInvocations.Count).IsEqualTo(0);
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_WithLifecycleStageMode_SkipsImmediateProcessingAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AsLifecycleStage; // Different mode
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act
    await dispatcher.LocalInvokeAsync<TestResult>(command);

    // Assert - Dispatcher should skip immediate processing when using lifecycle stage mode
    // (ReceptorInvoker still processes tags at lifecycle stages; only check Dispatcher-specific stage)
    var dispatcherInvocations = spyProcessor.AllInvocations
        .Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(dispatcherInvocations.Count).IsEqualTo(0);
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_WithNoTagProcessor_DoesNotThrowAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    // Create dispatcher WITHOUT registering IMessageTagProcessor
    var dispatcher = _createDispatcherWithoutProcessor(options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act & Assert - Should not throw even without a processor
    var result = await dispatcher.LocalInvokeAsync<TestResult>(command);
    await Assert.That(result).IsNotNull();
    await Assert.That(result.Processed).IsTrue();
  }

  [Test]
  [NotInParallel]
  public async Task SendAsync_WithTagProcessingEnabled_InvokesTagProcessorAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act
    await dispatcher.SendAsync(command);

    // Assert - the dispatcher processes tags once after the receptor, as on a local invoke. The lifecycle
    // stages a send's local run now fires (PostLifecycle, #1413) process tags too, as they do on every path
    var afterReceptor = spyProcessor.AllInvocations.Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(afterReceptor.Count).IsEqualTo(1);
    await Assert.That(afterReceptor[0].Message).IsEqualTo(command);
    await Assert.That(afterReceptor[0].MessageType).IsEqualTo(typeof(TestCommand));
    await Assert.That(spyProcessor.AllInvocations.Select(i => i.Stage).ToArray())
      .Contains(LifecycleStage.PostLifecycleInline).Because("a send's local run fires PostLifecycle, which processes tags (#1413)");
  }

  [Test]
  [NotInParallel]
  public async Task SendAsync_VoidReceptor_WithTagProcessingEnabled_InvokesTagProcessorAsync() {
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new TestVoidCommand(Guid.CreateVersion7());

    var receipt = await dispatcher.SendAsync(command);

    await Assert.That(receipt.Status).IsEqualTo(DeliveryStatus.Delivered);
    var afterReceptor = spyProcessor.AllInvocations.Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(afterReceptor.Count).IsEqualTo(1);
    await Assert.That(afterReceptor[0].Message).IsEqualTo(command);
  }

  [Test]
  [NotInParallel]
  public async Task SendAsync_WithTagProcessingDisabled_SkipsTagProcessorAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = false; // Disabled
    });
    var command = new TestCommand(Guid.CreateVersion7(), "Test");

    // Act
    await dispatcher.SendAsync(command);

    // Assert - Tag processor should NOT be invoked
    await Assert.That(spyProcessor.InvocationCount).IsEqualTo(0);
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_MultipleCommands_ProcessesTagsForEachAsync() {
    // Arrange
    TestCommandReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessor(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command1 = new TestCommand(Guid.CreateVersion7(), "Test1");
    var command2 = new TestCommand(Guid.CreateVersion7(), "Test2");
    var command3 = new TestCommand(Guid.CreateVersion7(), "Test3");

    // Act
    await dispatcher.LocalInvokeAsync<TestResult>(command1);
    await dispatcher.LocalInvokeAsync<TestResult>(command2);
    await dispatcher.LocalInvokeAsync<TestResult>(command3);

    // Assert - Dispatcher should invoke tag processor for each command at AfterReceptorCompletion
    // (ReceptorInvoker also processes tags at lifecycle stages; filter to Dispatcher-specific stage)
    var dispatcherInvocations = spyProcessor.AllInvocations
        .Where(i => i.Stage == LifecycleStage.AfterReceptorCompletion).ToList();
    await Assert.That(dispatcherInvocations.Count).IsEqualTo(3);
    await Assert.That(dispatcherInvocations[0].Message).IsEqualTo(command1);
    await Assert.That(dispatcherInvocations[1].Message).IsEqualTo(command2);
    await Assert.That(dispatcherInvocations[2].Message).IsEqualTo(command3);
  }

  [Test]
  [NotInParallel]
  public async Task LocalInvokeAsync_ReceptorThrows_DoesNotInvokeTagProcessorAsync() {
    // Arrange
    ThrowingReceptor.Reset();
    var spyProcessor = new SpyMessageTagProcessor();
    var dispatcher = _createDispatcherWithProcessorForThrowing(spyProcessor, options => {
      options.EnableTagProcessing = true;
      options.TagProcessingMode = TagProcessingMode.AfterReceptorCompletion;
    });
    var command = new ThrowingCommand(Guid.CreateVersion7());

    // Act & Assert - Receptor throws, tag processor should NOT be invoked
    await Assert.That(async () => await dispatcher.LocalInvokeAsync<ThrowingResult>(command))
        .ThrowsExactly<InvalidOperationException>();
    await Assert.That(spyProcessor.InvocationCount).IsEqualTo(0);
  }

  // Command/result for throwing receptor test
  public record ThrowingCommand(Guid Id);
  public record ThrowingResult(Guid Id);

  // Receptor that always throws
  public class ThrowingReceptor : IReceptor<ThrowingCommand, ThrowingResult> {
    public static void Reset() { /* the fake has nothing to do here */ }

    public ValueTask<ThrowingResult> HandleAsync(ThrowingCommand message, CancellationToken cancellationToken = default) {
      throw new InvalidOperationException("Receptor failed");
    }
  }

  // Helper to create a dispatcher with a spy processor
  private static IDispatcher _createDispatcherWithProcessor(
      SpyMessageTagProcessor spyProcessor,
      Action<WhizbangCoreOptions>? configure = null) {
    var services = new ServiceCollection();

    // Exempt test message types from security — these tests are about tag processing, not security
    services.AddWhizbangMessageSecurity(options => {
      options.ExemptMessageTypes.Add(typeof(TestCommand));
      options.ExemptMessageTypes.Add(typeof(TestVoidCommand));
    });

    services.AddWhizbang(options => configure?.Invoke(options));

    // Replace the registered IMessageTagProcessor with our spy
    var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IMessageTagProcessor));
    if (descriptor != null) {
      services.Remove(descriptor);
    }
    services.AddSingleton<IMessageTagProcessor>(spyProcessor);

    // Register service instance provider (required dependency)
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
        new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));

    // Register receptors and dispatcher
    services.AddReceptors();
    services.AddWhizbangDispatcher();

    var serviceProvider = services.BuildServiceProvider();
    // The dispatch seam refuses while the schema gate is closed; this fixture has no database
    // and no migrations — open the gate, exactly as the initializer would after migrating.
    serviceProvider.GetService<Whizbang.Core.Workers.ISchemaReadyGate>()?.MarkReady();
    return serviceProvider.GetRequiredService<IDispatcher>();
  }

  // Helper to create a dispatcher without a tag processor
  private static IDispatcher _createDispatcherWithoutProcessor(Action<WhizbangCoreOptions>? configure = null) {
    var services = new ServiceCollection();

    // Exempt test message types from security — these tests are about tag processing, not security
    services.AddWhizbangMessageSecurity(options => options.ExemptMessageTypes.Add(typeof(TestCommand)));

    services.AddWhizbang(options => configure?.Invoke(options));

    // Remove the IMessageTagProcessor registration to test null handling
    var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IMessageTagProcessor));
    if (descriptor != null) {
      services.Remove(descriptor);
    }

    // Register service instance provider (required dependency)
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
        new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));

    // Register receptors and dispatcher
    services.AddReceptors();
    services.AddWhizbangDispatcher();

    var serviceProvider = services.BuildServiceProvider();
    // The dispatch seam refuses while the schema gate is closed; this fixture has no database
    // and no migrations — open the gate, exactly as the initializer would after migrating.
    serviceProvider.GetService<Whizbang.Core.Workers.ISchemaReadyGate>()?.MarkReady();
    return serviceProvider.GetRequiredService<IDispatcher>();
  }

  // Helper for throwing receptor test (needs separate because of generated dispatcher lookup)
  private static IDispatcher _createDispatcherWithProcessorForThrowing(
      SpyMessageTagProcessor spyProcessor,
      Action<WhizbangCoreOptions>? configure = null) {
    var services = new ServiceCollection();

    // Exempt ThrowingCommand from security — this test is about tag processing, not security
    services.AddWhizbangMessageSecurity(options => options.ExemptMessageTypes.Add(typeof(ThrowingCommand)));

    services.AddWhizbang(options => configure?.Invoke(options));

    // Replace the registered IMessageTagProcessor with our spy
    var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IMessageTagProcessor));
    if (descriptor != null) {
      services.Remove(descriptor);
    }
    services.AddSingleton<IMessageTagProcessor>(spyProcessor);

    // Register service instance provider (required dependency)
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
        new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));

    // Register receptors and dispatcher
    services.AddReceptors();
    services.AddWhizbangDispatcher();

    var serviceProvider = services.BuildServiceProvider();
    // The dispatch seam refuses while the schema gate is closed; this fixture has no database
    // and no migrations — open the gate, exactly as the initializer would after migrating.
    serviceProvider.GetService<Whizbang.Core.Workers.ISchemaReadyGate>()?.MarkReady();
    return serviceProvider.GetRequiredService<IDispatcher>();
  }
}
