// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;
using Whizbang.Sagas.Tests.Generators;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Registering a saga brings its defaults (#2739): a container with only a saga's registration, hand-written or
/// generated, resolves the saga's service on the host's configured <c>Whizbang:Sagas</c> values, and
/// <c>AddWhizbangSagas(configure)</c> customizes the container's one options instance whether it is called before or
/// after the saga registration. The per-item stream namespace keeps its first-registration rule.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/SagaServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
public class SagaRegistrationDefaultsTests {
  private static readonly Guid _other = Guid.Parse("0c0ffee0-0000-4000-8000-000000002739");

  /// <summary>A container with only <c>AddSagaService</c> resolves the service, on the configured values.</summary>
  [Test]
  public async Task AddSagaServiceOnly_ResolvesTheServiceOnConfiguredValuesAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = _withConfiguration();
    services.AddSagaService<HandWrittenSaga>(HandWrittenSaga.NAME, TimeSpan.FromHours(1));
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var saga = scope.ServiceProvider.GetRequiredService<HandWrittenSaga>();

    await Assert.That(saga.Options).IsSameReferenceAs(provider.GetRequiredService<SagaOptions>());
    await Assert.That(saga.Options.MinWatchdogDelay).IsEqualTo(TimeSpan.FromSeconds(11)).Because("Whizbang:Sagas binds with no AddWhizbangSagas call");
    await Assert.That(provider.GetRequiredService<ISagaItemStreamIdDeriver>()).IsNotNull();
    await Assert.That(SagaItemStreams.AppDefaultNamespace).IsEqualTo(SagaItemStreams.DefaultNamespace)
      .Because("a host that never customizes applies its namespace process-wide when its options resolve");
  }

  /// <summary>A container with only a generated saga's registration resolves the generated service, on the configured values.</summary>
  [Test]
  public async Task GeneratedSagaRegistrationOnly_ResolvesTheServiceOnConfiguredValuesAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = _withConfiguration();
    services.AddGeneratorTestDefaultSaga();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var saga = scope.ServiceProvider.GetRequiredService<GeneratorTestDefaultSaga.Service>();

    await Assert.That(saga).IsNotNull();
    await Assert.That(provider.GetRequiredService<SagaOptions>().MinWatchdogDelay).IsEqualTo(TimeSpan.FromSeconds(11));
  }

  /// <summary>
  /// <c>AddWhizbangSagas</c> called before and after the saga registration customizes one options instance with both
  /// calls' changes, and registers the infrastructure once.
  /// </summary>
  [Test]
  public async Task AddWhizbangSagas_BeforeAndAfterTheSagaRegistration_OneOptionsInstanceWithEveryCustomizationAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<ISagaEventEmitter>(new ClaimTableEmitter(new ClaimTable(new ManualClock(DateTimeOffset.UnixEpoch))));
    services.AddWhizbangSagas(o => o.PerItemStreamNamespace = _other);
    services.AddSagaService<HandWrittenSaga>(HandWrittenSaga.NAME, TimeSpan.FromHours(1));
    services.AddWhizbangSagas(o => o.MinWatchdogDelay = TimeSpan.FromSeconds(7));
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var saga = scope.ServiceProvider.GetRequiredService<HandWrittenSaga>();

    await Assert.That(services.Count(d => d.ServiceType == typeof(SagaOptions))).IsEqualTo(1);
    await Assert.That(services.Count(d => d.ImplementationType == typeof(SagaWatchdogTickRouterRegistrar))).IsEqualTo(1);
    await Assert.That((saga.Options.MinWatchdogDelay, saga.Options.PerItemStreamNamespace)).IsEqualTo((TimeSpan.FromSeconds(7), _other));
    await Assert.That(SagaItemStreams.AppDefaultNamespace).IsEqualTo(_other)
      .Because("the customization applies the namespace process-wide when it is made, before anything resolves");
  }

  /// <summary>
  /// A host that never customizes, resolving after another registration set a different process-wide namespace, keeps
  /// the first and says so, naming both.
  /// </summary>
  [Test]
  public async Task AddSagaServiceOnly_AfterAnotherNamespaceWasSet_KeepsTheFirstAndWarnsAsync() {
    using var namespaceScope = SagaItemStreams.ResetAppDefaultNamespaceForTesting();
    new ServiceCollection().AddWhizbangSagas(o => o.PerItemStreamNamespace = _other);
    var logged = new List<string>();
    var services = _withConfiguration();
    services.AddSingleton<ILoggerProvider>(new ListLoggerProvider(logged));
    services.AddSagaService<HandWrittenSaga>(HandWrittenSaga.NAME, TimeSpan.FromHours(1));
    await using var provider = services.BuildServiceProvider();

    _ = provider.GetRequiredService<SagaOptions>();
    _ = provider.GetRequiredService<SagaOptions>();

    await Assert.That(SagaItemStreams.AppDefaultNamespace).IsEqualTo(_other);
    await Assert.That(logged.Count).IsEqualTo(1);
    await Assert.That(logged[0]).Contains(_other.ToString()).And.Contains(SagaItemStreams.DefaultNamespace.ToString());
  }

  /// <summary>Both registration surfaces refuse a null collection.</summary>
  [Test]
  public async Task TryAddWhizbangSagas_NullServices_ThrowsAsync() {
    await Assert.That(() => SagaServiceCollectionExtensions.TryAddWhizbangSagas(null!)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => SagaServiceCollectionExtensions.AddSagaService<HandWrittenSaga>(null!, "S", TimeSpan.FromHours(1)))
      .ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => new ServiceCollection().AddSagaService<HandWrittenSaga>(" ", TimeSpan.FromHours(1))).ThrowsExactly<ArgumentException>();
    await Assert.That(() => new ServiceCollection().AddSagaService<HandWrittenSaga>("S", TimeSpan.Zero)).ThrowsExactly<ArgumentOutOfRangeException>();
  }

  private static ServiceCollection _withConfiguration() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:Sagas:MinWatchdogDelay"] = "00:00:11" }).Build());
    services.AddSingleton<ISagaEventEmitter>(new ClaimTableEmitter(new ClaimTable(new ManualClock(DateTimeOffset.UnixEpoch))));
    return services;
  }

  /// <summary>A hand-written saga service, built by the container from the host's options.</summary>
  internal sealed class HandWrittenSaga(ISagaEventEmitter emitter, SagaOptions options, ILogger<HandWrittenSaga> logger)
    : BaseSagaService<ProbeSaga.InitiatedEvent, ProbeSaga.ItemsDispatchedEvent, ProbeSaga.ItemStartedEvent,
                      ProbeSaga.ItemCompletedEvent, ProbeSaga.ItemFailedEvent, ProbeSaga.CompletedEvent,
                      ProbeSaga.ResetEvent, ProbeSaga.HookStartedEvent, ProbeSaga.HookCompletedEvent>(
        NAME, emitter, itemRepository: null, terminalReader: null, options, logger) {
    public const string NAME = "RegistrationDefaults";

    public SagaOptions Options { get; } = options;

    protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.CompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) => new();
  }

  private sealed class ListLoggerProvider(List<string> logged) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(logged);
    public void Dispose() { }

    private sealed class ListLogger(List<string> logged) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        if (IsEnabled(logLevel)) {
          lock (logged) {
            logged.Add(formatter(state, exception));
          }
        }
      }
    }
  }
}
