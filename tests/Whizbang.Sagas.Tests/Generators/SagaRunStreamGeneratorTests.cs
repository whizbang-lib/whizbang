// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;

namespace Whizbang.Sagas.Tests.Generators;

/// <summary>
/// A saga run's stream is a run stream (#2765). End-to-end: the declarations in <c>GeneratorTestSagas.cs</c> are compiled by
/// the saga generator in this project, whose module initializer registers each saga's run stream at assembly load, so a
/// host that configures nothing appends to an archived run stream with <see cref="AppendToArchivedPolicy.AutoRestore"/>,
/// and the end-of-life policy waits for the run's closed claim before it ends the stream.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/SagaRunStreams.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
[Category("Generator")]
public class SagaRunStreamGeneratorTests {
  private static string _runType<TInitiated>() => TypeNameFormatter.FormatClrTypeName(typeof(TInitiated));

  /// <summary>Every declared saga is a run stream without anyone calling Register, with or without a generated service.</summary>
  [Test]
  public async Task GeneratedSagas_AreRegisteredAsRunStreams_KeyedAsTheLedgerRecordsTheirStreamTypeAsync() {
    var all = RunStreamDeclarations.All();

    await Assert.That(all).Contains(new RunStreamDeclaration(
      _runType<GeneratorTestDefaultSaga.InitiatedEvent>(), "saga-closed:GeneratorTestDefault:"));
    await Assert.That(all).Contains(new RunStreamDeclaration(
      _runType<GeneratorTestCustomBaseSaga.InitiatedEvent>(), "saga-closed:GeneratorTestCustomBase:"));
    await Assert.That(all).Contains(new RunStreamDeclaration(
      _runType<GeneratorTestSignalsOutcomeSaga.InitiatedEvent>(), "saga-closed:GeneratorTestSignalsOutcome:"))
      .Because("GenerateService = false does not exempt a saga: its runs are stored the same way");
  }

  /// <summary>
  /// #3355: every declared saga names the events that end a run of it and those that open one again, in the form the event
  /// store records a type. A stall and an outcome signal are neither.
  /// </summary>
  [Test]
  public async Task GeneratedSagas_RegisterTheEventsThatEndARun_AndThoseThatOpenItAgainAsync() {
    var type = _runType<GeneratorTestDefaultSaga.InitiatedEvent>();

    await Assert.That(RunStreamDeclarations.Endings().Where(e => e.StreamType == type)).IsEquivalentTo([
      _ending<GeneratorTestDefaultSaga.CompletedEvent>(type), _ending<SagaCanceledEvent>(type), _ending<SagaAbandonedEvent>(type),
      _ending<SagaClosedEvent>(type), _ending<GeneratorTestDefaultSaga.InitiatedEvent>(type, reopens: true),
      _ending<GeneratorTestDefaultSaga.ResetEvent>(type, reopens: true),
    ]);
  }

  private static RunEndingEvent _ending<TEvent>(string streamType, bool reopens = false) =>
    new(streamType, TypeNameFormatter.Format(typeof(TEvent)), reopens);

  /// <summary>Each event a saga stores on its run's stream says that the stream is that run (#3359); an item event does not.</summary>
  [Test]
  public async Task GeneratedSagas_RegisterEveryEventOfTheRun_AndNoItemEventAsync() {
    var events = RunStreamDeclarations.Events().Where(e => e.StreamType == _runType<GeneratorTestDefaultSaga.InitiatedEvent>()).Select(e => e.EventType);

    await Assert.That(events).IsEquivalentTo([
      TypeNameFormatter.FormatClrTypeName(typeof(GeneratorTestDefaultSaga.ItemsDispatchedEvent)),
      TypeNameFormatter.FormatClrTypeName(typeof(GeneratorTestDefaultSaga.CompletedEvent)),
      TypeNameFormatter.FormatClrTypeName(typeof(GeneratorTestDefaultSaga.ResetEvent)),
      TypeNameFormatter.FormatClrTypeName(typeof(GeneratorTestDefaultSaga.HookStartedEvent)),
      TypeNameFormatter.FormatClrTypeName(typeof(GeneratorTestDefaultSaga.HookCompletedEvent)),
    ]).Because("an item event may be stored on the item's own stream, which is not a run");
    await Assert.That(() => SagaRunStreams.RegisterEvents<GeneratorTestDefaultSaga.InitiatedEvent>((IReadOnlyList<Type>)null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// The framework's own saga events, exactly those <see cref="SagaFrameworkEventStreamIds"/> stores on a saga's stream,
  /// and the initiated event of any generated saga mark a stream as a run whose type they do not tell (#3359).
  /// </summary>
  [Test]
  public async Task TheFrameworksOwnSagaEvents_AreRegisteredAsARunsEvents_OfNoOneTypeAsync() {
    var untyped = RunStreamDeclarations.Events().Where(e => e.StreamType is null).ToList();
    var streamIds = new SagaFrameworkEventStreamIds();
    var stream = Guid.CreateVersion7();
    var onTheSagasStream = typeof(SagaRunStreams).Assembly.GetTypes()
      .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(ISagaEvent)) && t.GetConstructor(Type.EmptyTypes) is not null
        && streamIds.SetStreamId(Activator.CreateInstance(t)!, stream))
      .ToList();

    await Assert.That(onTheSagasStream).IsNotEmpty();
    await Assert.That(SagaRunStreams.FrameworkEvents).IsEquivalentTo(onTheSagasStream)
      .Because("a new framework event stored on a saga's stream is evidence of a run too");
    foreach (var type in onTheSagasStream) {
      await Assert.That(untyped).Contains(new RunStreamEvent(null, TypeNameFormatter.FormatClrTypeName(type)));
    }
    await Assert.That(untyped).Contains(new RunStreamEvent(null, "SagaInitiatedEvent", IsSuffix: true));
    await Assert.That(untyped).Contains(new RunStreamEvent(null, "+InitiatedEvent", IsSuffix: true))
      .Because("a run of a [Saga] since removed from the code still holds its initiated event");
  }

  /// <summary>The closed claim prefix followed by a run's stream id is exactly the run's closed claim.</summary>
  [Test]
  public async Task TheRegisteredPrefix_FollowedByTheRunsStreamId_IsTheRunsClosedClaimAsync() {
    var run = RunStreamDeclarations.All().Single(d => d.StreamType == _runType<GeneratorTestDefaultSaga.InitiatedEvent>());
    var sagaId = Guid.CreateVersion7();

    await Assert.That(run.ClosedClaimKeyPrefix + sagaId).IsEqualTo(SagaClosedGuard.ClaimKey(GeneratorTestDefaultSaga.SagaName, sagaId))
      .Because("the candidate query matches the claim by this text, so it must be the key the run's books are closed under");
  }

  /// <summary>
  /// A host that configures nothing stores AutoRestore for the run stream type; an explicit configured policy still wins.
  /// </summary>
  [Test]
  public async Task AHostThatConfiguresNothing_RestoresAnArchivedRunStream_AndConfigurationStillWinsAsync() {
    var type = _runType<GeneratorTestDefaultSaga.InitiatedEvent>();
    var defaults = _lifecycle();
    var configured = _lifecycle(($"Whizbang:StreamLifecycle:Types:{type}:AppendToArchived", "Refuse"));

    await Assert.That(defaults.AppendToArchivedPolicies()).Contains(new StreamTypePolicy(type, AppendToArchivedPolicy.AutoRestore));
    await Assert.That(configured.Types[type].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.Refuse);
  }

  /// <summary>The register call refuses a blank saga name, which would make every run's claim prefix the same.</summary>
  [Test]
  public async Task Register_ABlankSagaName_IsRefusedAsync() {
    await Assert.That(() => SagaRunStreams.Register<GeneratorTestDefaultSaga.InitiatedEvent>(" ")).Throws<ArgumentException>();
  }

  private static StreamLifecycleOptions _lifecycle(params (string Key, string Value)[] values) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build());
    services.AddWhizbangWorkers();
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;
  }
}
