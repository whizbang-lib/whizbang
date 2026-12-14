// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Helpers;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// Tests for PerspectiveRebuilder — verifies all rebuild modes and error handling.
/// </summary>
public class PerspectiveRebuilderTests {
  [Test]
  public async Task RebuildInPlaceAsync_WithRegisteredPerspective_ProcessesAllStreamsAsync() {
    // Arrange
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var eventStoreQuery = new FakeEventStoreQuery([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(3);
    await Assert.That(result.PerspectiveName).IsEqualTo("TestPerspective");
    await Assert.That(runner.RunCount).IsEqualTo(3);
  }

  [Test]
  public async Task RebuildStreamsAsync_WithSpecificStreams_OnlyProcessesThoseAsync() {
    // Arrange
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var eventStoreQuery = new FakeEventStoreQuery([]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);
    var targetStreams = new[] { Guid.NewGuid(), Guid.NewGuid() };

    // Act
    var result = await rebuilder.RebuildStreamsAsync("TestPerspective", targetStreams);

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
    await Assert.That(runner.RunCount).IsEqualTo(2);
  }

  [Test]
  public async Task RebuildStreamsAsync_SkipsEphemeralStreams_DoesNotReplayThemAsync() {
    // Arrange — an ephemeral stream must never be replayed on rebuild: its events self-destruct and its
    // bodies are reaped, so replaying it would corrupt the projection. The guard resolves IWorkCoordinator
    // (optional) and refuses ephemeral streams up front.
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var sourced1 = Guid.NewGuid();
    var ephemeral = Guid.NewGuid();
    var sourced2 = Guid.NewGuid();
    var eventStoreQuery = new FakeEventStoreQuery([]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    services.AddSingleton<IWorkCoordinator>(new FakeEphemeralCoordinator(ephemeral));
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildStreamsAsync("TestPerspective", [sourced1, ephemeral, sourced2]);

    // Assert — the two Sourced streams rebuild; the ephemeral one is refused and never replayed.
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(2).Because("Only the two Sourced streams are rebuilt.");
    await Assert.That(runner.RunCount).IsEqualTo(2).Because("The ephemeral stream is never replayed — no corruption from reaped bodies.");
    await Assert.That(result.StreamsRequested).IsEqualTo(3);
    await Assert.That(result.StreamsRefused).IsEqualTo(1).Because("The refusal is counted, not only logged (#1162).");
  }

  /// <summary>
  /// Every named stream refused is not a success (#1162): 32 ephemeral streams named explicitly came back Success with
  /// nothing rebuilt, and no caller could tell that from a correct no-op.
  /// </summary>
  /// <summary>
  /// A stream folded whose row the store left untouched is not a stream with no events (#1346): the message said "had
  /// no events" for three streams whose writes the ordering guard had refused, and sent the investigation the wrong way.
  /// </summary>
  [Test]
  public async Task RebuildStreamsAsync_WhenNothingIsRebuilt_SaysWhichStreamsWereFoldedAndWhichHadNoEventsAsync() {
    var folded = Guid.NewGuid();
    var empty = Guid.NewGuid();
    var runner = new FakePerspectiveRunner { Unchanged = [folded], Empty = [empty] };
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(runner));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery([]));
    var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);

    var result = await rebuilder.RebuildStreamsAsync("TestPerspective", [folded, empty]);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsProcessed).IsEqualTo(0);
    await Assert.That(result.Error).Contains("1 folded but left the row unchanged");
    await Assert.That(result.Error).Contains("1 had no events for this perspective");
  }

  [Test]
  public async Task RebuildStreamsAsync_WhenEveryNamedStreamIsRefused_ReportsTheRefusalsAsAFailureAsync() {
    var runner = new FakePerspectiveRunner();
    var ephemeral = Guid.NewGuid();
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(runner));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery([]));
    services.AddSingleton<IWorkCoordinator>(new FakeEphemeralCoordinator(ephemeral));
    var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);

    var result = await rebuilder.RebuildStreamsAsync("TestPerspective", [ephemeral]);

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsRequested).IsEqualTo(1);
    await Assert.That(result.StreamsRefused).IsEqualTo(1);
    await Assert.That(result.StreamsProcessed).IsEqualTo(0);
    await Assert.That(result.Error).Contains("state-based");
    await Assert.That(runner.RunCount).IsEqualTo(0);
  }

  /// <summary>
  /// #2255: a stream an allowed pair mixed rebuilds for a read model that applies only the Sourced type (the rebuild
  /// passes over the allowed ephemeral type, under its every stored name), and stays refused for the opted-in read model,
  /// whose full rebuild is refused like any ephemeral read model's.
  /// </summary>
  [Test]
  public async Task RebuildStreamsAsync_AnAllowedMixedStream_RebuildsForADurableOnlyReadModel_AndStaysRefusedForTheOptedInOneAsync() {
    var pinged = TypeNameFormatter.Format(typeof(RebuildMixPinged));
    var opened = TypeNameFormatter.Format(typeof(RebuildMixOpened));
    var mixed = Guid.NewGuid();
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistryWithInfo(runner, [
      new PerspectiveRegistrationInfo("App.Orders", "global::App.Orders", "global::App.OrderModel", [opened]),
      new PerspectiveRegistrationInfo("App.Board", "global::App.Board", "global::App.BoardModel", [pinged, opened]) {
        MixedStreams = MixedStreams.Allow,
        MixedStreamPairs = [new MixedStreamPair(pinged, opened)],
      },
    ]);
    var coordinator = new MixAwareCoordinator(mixed, pinged);
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery([]));
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IMessageTypeCatalog>(new MixCatalog(
      new MessageTypeCatalogEntry(typeof(RebuildMixPinged), TypeNameFormatter.FormatClrTypeName(typeof(RebuildMixPinged)), "event", null) {
        FormerNames = ["Old.RebuildMixPinged"],
      }));
    var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);

    var durable = await rebuilder.RebuildStreamsAsync("App.Orders", [mixed]);
    var optedIn = await rebuilder.RebuildStreamsAsync("App.Board", [mixed]);

    await Assert.That(durable.StreamsRefused).IsEqualTo(0).Because("a read model applying only the Sourced type rebuilds the mixed stream");
    await Assert.That(durable.StreamsProcessed).IsEqualTo(1);
    await Assert.That(coordinator.Ignored).IsEquivalentTo([pinged, $"Old.RebuildMixPinged, {typeof(RebuildMixPinged).Assembly.GetName().Name}"])
      .Because("the allowed ephemeral type is passed over under every name it is stored by");
    await Assert.That(optedIn.StreamsRefused).IsEqualTo(1).Because("the opted-in read model applies the ephemeral type: its full rebuild is refused");
    await Assert.That(optedIn.Success).IsFalse();
    await Assert.That(runner.RunCount).IsEqualTo(1);
  }

  private sealed class MixAwareCoordinator(Guid mixedStream, string allowedEphemeralType) : IWorkCoordinator {
    public List<string> Ignored { get; } = [];
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(s => s == mixedStream)]);
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, IReadOnlyList<string> ignoredEphemeralTypes, CancellationToken cancellationToken = default) {
      Ignored.AddRange(ignoredEphemeralTypes);
      return ignoredEphemeralTypes.Contains(allowedEphemeralType)
        ? Task.FromResult<IReadOnlyCollection<Guid>>([])
        : GetStateBasedStreamIdsAsync(streamIds, cancellationToken);
    }
  }

  private sealed class MixCatalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }

  private sealed record RebuildMixPinged;
  private sealed record RebuildMixOpened;

  private sealed class FakeEphemeralCoordinator(Guid ephemeralStream) : IWorkCoordinator {
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(s => s == ephemeralStream)]);
  }

  [Test]
  public async Task RebuildInPlaceAsync_WithUnknownPerspective_ReturnsFailureAsync() {
    // Arrange
    var registry = new FakePerspectiveRunnerRegistry(runner: null);
    var eventStoreQuery = new FakeEventStoreQuery([]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("NonexistentPerspective");

    // Assert
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error).Contains("No runner found");
  }

  [Test]
  public async Task GetRebuildStatusAsync_WithNoActiveRebuild_ReturnsNullAsync() {
    // Arrange
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(null));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery([]));
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var status = await rebuilder.GetRebuildStatusAsync("TestPerspective");

    // Assert
    await Assert.That(status).IsNull();
  }

  [Test]
  public async Task RebuildInPlaceAsync_WithFailingStream_ContinuesWithOtherStreamsAsync() {
    // Arrange
    var runner = new FakePerspectiveRunner { FailOnStreamIndex = 1 };
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var eventStoreQuery = new FakeEventStoreQuery(streams);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert: the other streams still rebuild, but a failed stream is not a clean success (#2376)
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
    await Assert.That(runner.RunCount).IsEqualTo(3); // All 3 attempted
  }

  /// <summary>
  /// #3103: a transient database failure (here a pooler's query wait timeout, 08P01) is retried with bounded backoff,
  /// as the outbox and inbox batchers retry it, so a short pool saturation does not fail the stream.
  /// </summary>
  [Test]
  public async Task Rebuild_StreamHitsTransientDatabaseFailureOnce_RetriesAndRebuildsItAsync() {
    var runner = new FakePerspectiveRunner { TransientFailOnStreamIndex = 1 };
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(runner));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery(streams));
    await using var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);

    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    await Assert.That(result.StreamsFailed).IsEqualTo(0);
    await Assert.That(result.StreamsProcessed).IsEqualTo(3);
    await Assert.That(runner.RunCount).IsEqualTo(4).Because("the stream that hit the failure was replayed once more");
  }

  /// <summary>#3103: a transient failure that outlasts the retries fails the stream after its bounded attempts.</summary>
  [Test]
  public async Task Rebuild_AStreamWhoseTransientFailureOutlastsItsRetries_FailsAfterItsAttemptsAsync() {
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var runner = new FakePerspectiveRunner { AlwaysTransientFor = streams[1] };
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(runner));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery(streams));
    await using var sp = services.BuildServiceProvider();
    var rebuilder = new PerspectiveRebuilder(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);

    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
    await Assert.That(runner.RunCount).IsEqualTo(2 + PerspectiveRebuilder.TRANSIENT_ATTEMPTS)
      .Because("the failing stream was tried its bounded number of times, the first attempt included");
  }

  [Test]
  public async Task RebuildBlueGreenAsync_CompletesSuccessfullyAsync() {
    // Arrange
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var eventStoreQuery = new FakeEventStoreQuery([Guid.NewGuid()]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildBlueGreenAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.Duration.TotalMilliseconds).IsGreaterThanOrEqualTo(0);
  }

  [Test]
  public async Task RebuildInPlaceAsync_WithUnknownPerspective_ErrorIncludesRegisteredNamesAsync() {
    // Arrange — covers line 60: detailed error message with registered perspectives
    var registry = new FakePerspectiveRunnerRegistryWithInfo(runner: null, [
      new PerspectiveRegistrationInfo("MyApp.OrderPerspective", "global::MyApp.OrderPerspective", "global::MyApp.OrderModel", []),
      new PerspectiveRegistrationInfo("MyApp.InventoryPerspective", "global::MyApp.InventoryPerspective", "global::MyApp.InventoryModel", [])
    ]);
    var eventStoreQuery = new FakeEventStoreQuery([]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("NonexistentPerspective");

    // Assert — error should include the registered perspective names
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error).Contains("No runner found");
    await Assert.That(result.Error).Contains("MyApp.OrderPerspective");
    await Assert.That(result.Error).Contains("MyApp.InventoryPerspective");
  }

  [Test]
  public async Task RebuildInPlaceAsync_WhenScopeCreationThrows_ReturnsFailureAsync() {
    // Arrange — covers lines 103-106 (outer catch block)
    var services = new ServiceCollection();
    // Don't register IPerspectiveRunnerRegistry — GetRequiredService will throw
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.Error).IsNotNull();
    await Assert.That(result.PerspectiveName).IsEqualTo("TestPerspective");
  }

  [Test]
  public async Task RebuildInPlaceAsync_CallsCompleter_WithSuccessfulCompletionsAsync() {
    // Arrange — covers the cursor-persistence fix: rebuilder now captures RunAsync's
    // PerspectiveCursorCompletion return value and flushes through IPerspectiveCheckpointCompleter.
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var eventStoreQuery = new FakeEventStoreQuery(streams);
    var completer = new RecordingCheckpointCompleter();

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    services.AddSingleton<IPerspectiveCheckpointCompleter>(completer);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(3);
    await Assert.That(completer.CompletionsReceived.Count).IsEqualTo(3);
    foreach (var completion in completer.CompletionsReceived) {
      await Assert.That(completion.PerspectiveName).IsEqualTo("TestPerspective");
      await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    }
    var receivedStreamIds = completer.CompletionsReceived.Select(c => c.StreamId).ToHashSet();
    foreach (var s in streams) {
      await Assert.That(receivedStreamIds.Contains(s)).IsTrue();
    }
  }

  [Test]
  public async Task RebuildInPlaceAsync_FailedStream_NotInCompletionsAsync() {
    // Arrange — failed streams must not be forwarded to the completer.
    var runner = new FakePerspectiveRunner { FailOnStreamIndex = 1 };
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var streams = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var eventStoreQuery = new FakeEventStoreQuery(streams);
    var completer = new RecordingCheckpointCompleter();

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    services.AddSingleton<IPerspectiveCheckpointCompleter>(completer);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert: the failed stream is reported (#2376), and its cursor is not completed
    await Assert.That(result.Success).IsFalse();
    await Assert.That(result.StreamsFailed).IsEqualTo(1);
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
    await Assert.That(completer.CompletionsReceived.Count).IsEqualTo(2);
    await Assert.That(completer.CompletionsReceived.Any(c => c.StreamId == streams[1])).IsFalse();
  }

  [Test]
  public async Task RebuildInPlaceAsync_WithoutCompleterRegistered_StillSucceedsAsync() {
    // Arrange — backward-compatible fallback: if no IPerspectiveCheckpointCompleter is
    // registered (e.g., caller pre-dates this feature), rebuild still updates projections.
    // Cursors won't be persisted, but the rebuild itself must not fail.
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var eventStoreQuery = new FakeEventStoreQuery([Guid.NewGuid()]);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    // NO IPerspectiveCheckpointCompleter registration.
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(1);
  }

  [Test]
  public async Task RebuildInPlaceAsync_WithSyncQueryable_UsesNonAsyncFallbackAsync() {
    // Arrange — covers lines 136-138 (sync IQueryable fallback in ToListAsync)
    // The default FakeEventStoreQuery returns a regular IQueryable (not IAsyncEnumerable),
    // so it exercises the else branch in ToListAsync
    var runner = new FakePerspectiveRunner();
    var registry = new FakePerspectiveRunnerRegistry(runner);
    var streamIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
    var eventStoreQuery = new FakeEventStoreQuery(streamIds);

    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    services.AddSingleton<IEventStoreQuery>(eventStoreQuery);
    var sp = services.BuildServiceProvider();
    var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

    var rebuilder = new PerspectiveRebuilder(scopeFactory, NullLogger<PerspectiveRebuilder>.Instance);

    // Act — FakeEventStoreQuery.Query returns a plain IQueryable (not IAsyncEnumerable),
    // triggering the sync fallback path in QueryableExtensions.ToListAsync
    var result = await rebuilder.RebuildInPlaceAsync("TestPerspective");

    // Assert
    await Assert.That(result.Success).IsTrue();
    await Assert.That(result.StreamsProcessed).IsEqualTo(2);
  }

  // --- Test Doubles ---

  private sealed class FakePerspectiveRunnerRegistryWithInfo(
      IPerspectiveRunner? runner,
      IReadOnlyList<PerspectiveRegistrationInfo> registrations) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => runner;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => registrations;
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class FakePerspectiveRunner : IPerspectiveRunner {
    public Type PerspectiveType => typeof(object); // Fake — no real perspective type
    public int RunCount { get; private set; }
    public int FailOnStreamIndex { get; init; } = -1;
    /// <summary>#3103: the run index that fails once with a transient database failure (a pool's query wait timeout).</summary>
    public int TransientFailOnStreamIndex { get; init; } = -1;
    /// <summary>#3103: a stream every run of which fails with a transient database failure.</summary>
    public Guid? AlwaysTransientFor { get; init; }
    /// <summary>Streams folded whose row the store left untouched, e.g. a write its ordering guard refused.</summary>
    public HashSet<Guid> Unchanged { get; init; } = [];
    /// <summary>Streams with no events for the perspective.</summary>
    public HashSet<Guid> Empty { get; init; } = [];

    public Task<PerspectiveCursorCompletion> RunAsync(
        Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) {
      var index = RunCount;
      RunCount++;

      if (index == FailOnStreamIndex) {
        throw new InvalidOperationException($"Simulated failure on stream index {index}");
      }
      if (index == TransientFailOnStreamIndex || streamId == AlwaysTransientFor) {
        throw new TransientDbException("08P01");
      }

      return Task.FromResult(new PerspectiveCursorCompletion {
        RowChanged = !Unchanged.Contains(streamId) && !Empty.Contains(streamId),
        StreamId = streamId,
        PerspectiveName = perspectiveName,
        LastEventId = Empty.Contains(streamId) ? Guid.Empty : Guid.NewGuid(),
        Status = PerspectiveProcessingStatus.Completed
      });
    }

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) =>
        RunAsync(streamId, perspectiveName, null, cancellationToken);

    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
  }

  /// <summary>A database failure with the SQL state a pooler's query wait timeout carries.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "A test double thrown and caught in-process; it is built only with a SQLSTATE.")]
  private sealed class TransientDbException(string sqlState) : System.Data.Common.DbException($"database failure {sqlState}") {
    public override string? SqlState => sqlState;
  }

  private sealed class FakePerspectiveRunnerRegistry(IPerspectiveRunner? runner) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => runner;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class RecordingCheckpointCompleter : IPerspectiveCheckpointCompleter {
    public List<PerspectiveCursorCompletion> CompletionsReceived { get; } = [];
    public int CallCount { get; private set; }

    public Task CompleteAsync(IReadOnlyList<PerspectiveCursorCompletion> completions, CancellationToken cancellationToken = default) {
      CallCount++;
      CompletionsReceived.AddRange(completions);
      return Task.CompletedTask;
    }
  }

  private sealed class FakeEventStoreQuery(Guid[] streamIds) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query =>
        streamIds.Select(id => new EventStoreRecord {
          Id = Guid.NewGuid(),
          StreamId = id,
          AggregateId = id,
          AggregateType = "Test",
          Version = 1,
          EventType = "TestEvent",
          EventData = JsonElement.Parse("{}"),
          Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
          CreatedAt = DateTime.UtcNow
        }).AsQueryable();

    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) =>
        Query.Where(e => e.StreamId == streamId);

    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) =>
        Query.Where(e => e.EventType == eventType);
  }

  // ---------------------------------------------------------------------------------------------
  // Stream-group presence reconcile. A rebuilt follower can end up holding rows for streams its
  // announcers no longer carry — the rebuild replays from the event store, which still has the
  // history the announcer already evicted. Reconciling after the replay is what removes them.
  // ---------------------------------------------------------------------------------------------

  private sealed class GroupAnnouncerModel;
  private sealed class GroupFollowerModel;

  private sealed class ReconcileCoordinator : IWorkCoordinator {
    public List<PerspectiveTableName> Tables { get; init; } = [];
    public List<(string Follower, IReadOnlyCollection<string> Announcers)> Reconciled { get; } = [];
    public List<IReadOnlyCollection<Guid>?> ReconciledScopes { get; } = [];

    public Task<IReadOnlyList<PerspectiveTableName>> GetPerspectiveTableNamesAsync(
        IReadOnlyCollection<string> clrTypeNames, CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<PerspectiveTableName>>(Tables);

    public Task<int> ReconcileFollowerPresenceAsync(
        string followerTable, IReadOnlyCollection<string> announcerTables, CancellationToken cancellationToken = default) {
      lock (Reconciled) { Reconciled.Add((followerTable, announcerTables)); }
      return Task.FromResult(0);
    }

    public Task<int> ReconcileFollowerPresenceAsync(
        string followerTable, IReadOnlyCollection<string> announcerTables, IReadOnlyCollection<Guid>? streamIds,
        CancellationToken cancellationToken = default) {
      lock (Reconciled) { ReconciledScopes.Add(streamIds); }
      return ReconcileFollowerPresenceAsync(followerTable, announcerTables, cancellationToken);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new WorkCoordinatorStatistics());
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
        Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
      => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default)
      => Task.CompletedTask;
  }

  private static PerspectiveRebuilder _rebuilderWith(
      ReconcileCoordinator? coordinator, out ReconcileCoordinator coord) {
    coord = coordinator ?? new ReconcileCoordinator();
    var services = new ServiceCollection();
    services.AddSingleton<IPerspectiveRunnerRegistry>(new FakePerspectiveRunnerRegistry(new FakePerspectiveRunner()));
    services.AddSingleton<IEventStoreQuery>(new FakeEventStoreQuery([Guid.NewGuid()]));
    if (coordinator is not null) {
      services.AddSingleton<IWorkCoordinator>(coord);
    }
    var sp = services.BuildServiceProvider();
    return new PerspectiveRebuilder(
      sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PerspectiveRebuilder>.Instance);
  }

  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task Rebuild_ForAPerspectiveInNoGroup_ReconcilesNothingAsync() {
    PerspectiveStreamGroupRegistry.Clear();
    try {
      var rebuilder = _rebuilderWith(new ReconcileCoordinator(), out var coord);

      await rebuilder.RebuildInPlaceAsync("NotAGroupMember");

      await Assert.That(coord.Reconciled).IsEmpty();
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }

  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task Rebuild_ForAnAnnouncerOnly_ReconcilesNothingAsync() {
    // Reconcile only makes sense for a follower: an announcer has no upstream to be absent from.
    PerspectiveStreamGroupRegistry.Clear();
    try {
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupAnnouncerModel), "g", announce: true, follow: false, bridge: false);
      var rebuilder = _rebuilderWith(new ReconcileCoordinator(), out var coord);

      await rebuilder.RebuildInPlaceAsync(typeof(GroupAnnouncerModel).FullName!);

      await Assert.That(coord.Reconciled).IsEmpty();
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }

  /// <summary>
  /// A rebuild of named streams reconciles only those streams' rows: only they were replayed. A multi-stream run rebuilds
  /// one stream per call, and each reconciling the whole follower table cost streams times rows.
  /// </summary>
  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task RebuildStreams_ForAFollower_ReconcilesOnlyThoseStreamsAsync() {
    PerspectiveStreamGroupRegistry.Clear();
    try {
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupAnnouncerModel), "g", announce: true, follow: false, bridge: false);
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupFollowerModel), "g", announce: false, follow: true, bridge: false);
      var coordinator = new ReconcileCoordinator {
        Tables = {
          new(typeof(GroupFollowerModel).FullName!, "wh_per_follower"),
          new(typeof(GroupAnnouncerModel).FullName!, "wh_per_announcer"),
        },
      };
      var rebuilder = _rebuilderWith(coordinator, out var coord);
      var stream = Guid.CreateVersion7();

      await rebuilder.RebuildStreamsAsync(typeof(GroupFollowerModel).FullName!, [stream]);

      await Assert.That(coord.ReconciledScopes).Count().IsEqualTo(1);
      await Assert.That(coord.ReconciledScopes[0]).IsNotNull()
        .Because("a rebuild of named streams scopes its reconcile to them");
      await Assert.That(coord.ReconciledScopes[0]).IsEquivalentTo([stream]);
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }

  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task Rebuild_ForAFollower_ReconcilesAgainstItsAnnouncersAsync() {
    PerspectiveStreamGroupRegistry.Clear();
    try {
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupAnnouncerModel), "g", announce: true, follow: false, bridge: false);
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupFollowerModel), "g", announce: false, follow: true, bridge: false);

      var coordinator = new ReconcileCoordinator {
        Tables = {
          new(typeof(GroupFollowerModel).FullName!, "wh_per_follower"),
          new(typeof(GroupAnnouncerModel).FullName!, "wh_per_announcer"),
        },
      };
      var rebuilder = _rebuilderWith(coordinator, out var coord);

      await rebuilder.RebuildInPlaceAsync(typeof(GroupFollowerModel).FullName!);

      await Assert.That(coord.Reconciled).IsNotEmpty();
      await Assert.That(coord.Reconciled[0].Follower).IsEqualTo("wh_per_follower");
      await Assert.That(coord.Reconciled[0].Announcers).Contains("wh_per_announcer");
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }

  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task Rebuild_WithNoCoordinatorRegistered_SkipsReconcileAsync() {
    // A host without a work coordinator can still rebuild; there is simply nothing to
    // reconcile against, and that must not fail the rebuild.
    PerspectiveStreamGroupRegistry.Clear();
    try {
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupFollowerModel), "g", announce: false, follow: true, bridge: false);
      var rebuilder = _rebuilderWith(null, out _);

      var result = await rebuilder.RebuildInPlaceAsync(typeof(GroupFollowerModel).FullName!);

      await Assert.That(result.Success).IsTrue();
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }

  [Test]
  [NotInParallel("PerspectiveStreamGroupRegistry")]
  public async Task Rebuild_WhenTheTablesCannotBeResolved_SkipsReconcileAsync() {
    PerspectiveStreamGroupRegistry.Clear();
    try {
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupAnnouncerModel), "g", announce: true, follow: false, bridge: false);
      PerspectiveStreamGroupRegistry.Register(
        typeof(GroupFollowerModel), "g", announce: false, follow: true, bridge: false);

      // No table names come back, so there is nothing to reconcile between.
      var rebuilder = _rebuilderWith(new ReconcileCoordinator(), out var coord);

      await rebuilder.RebuildInPlaceAsync(typeof(GroupFollowerModel).FullName!);

      await Assert.That(coord.Reconciled).IsEmpty();
    } finally {
      GeneratedRegistrations.RestoreStreamGroups();
    }
  }
}
