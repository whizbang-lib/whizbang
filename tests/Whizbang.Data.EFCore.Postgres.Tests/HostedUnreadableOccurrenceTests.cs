// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3285: an occurrence whose payload the running build cannot read ends in dead letters with its body, and the build
/// that can read it delivers it. Both builds are services started the way a consumer starts one, on one database, told
/// apart by their generation: the schedule worker fires the occurrence, the outbox drain dead-letters it, and the later
/// build's recovery replays it to its receptor with no operator action. The occurrence's type is a name of this run's own
/// that the first build has not registered.
/// </summary>
/// <remarks>
/// A second schedule on the same stream, due later and readable, is the signal that the first build is past the
/// occurrence: the drain takes a stream's rows in the order they fired. Nothing waits on time.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#an-occurrence-that-cannot-be-delivered</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedUnreadableOccurrenceTests {
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task AnOccurrenceTheBuildCannotRead_IsDeadLettered_AndDeliveredByTheBuildThatCanAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("hostedunread", cancellationToken: cancellationToken);
    var unknownName = $"{typeof(ScheduledPrefixTruncate).FullName}, UnreadableOccurrence.{(Guid)TrackedGuid.New():N}";
    var (control, lost, readable) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    try {
      var onFirstBuild = new RecordingTruncator(readable);
      using (var firstBuild = _buildHost(database.ConnectionString, onFirstBuild, "unreadable-build-1")) {
        await firstBuild.StartAsync(cancellationToken);
        await firstBuild.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
        var schedules = firstBuild.Services.GetRequiredService<IScheduleManager>();
        await schedules.CreateAsync(_oneShot(control, unknownName, lost, _alreadyDue), cancellationToken);
        await schedules.CreateAsync(
          _oneShot(control, TypeNameFormatter.Format(typeof(ScheduledPrefixTruncate)), readable, _alreadyDue.AddDays(1)), cancellationToken);
        await onFirstBuild.Called.WaitAsync(cancellationToken);
        await firstBuild.StopAsync(cancellationToken);
      }

      var deadLetter = await _deadLetterOfAsync(database.ConnectionString, unknownName, cancellationToken);
      await Assert.That(deadLetter.HasValue).IsTrue().Because("the occurrence is kept, not completed with its work undone");
      await Assert.That(deadLetter!.Value.Reason).IsEqualTo((int)MessageFailureReason.SerializerRegistrationMissing);
      await Assert.That(deadLetter.Value.Error).Contains(unknownName).And.Contains(deadLetter.Value.MessageId.ToString());
      await Assert.That(deadLetter.Value.Envelope).Contains(lost.ToString()).Because("its body is what a later build delivers");

      // The next build registers the type under the name the schedule was stored with.
      JsonContextRegistry.RegisterTypeName(
        unknownName, typeof(ScheduledPrefixTruncate), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
      var onNextBuild = new RecordingTruncator(lost);
      using var nextBuild = _buildHost(database.ConnectionString, onNextBuild, "unreadable-build-2");
      await nextBuild.StartAsync(cancellationToken);
      var through = await onNextBuild.Called.WaitAsync(cancellationToken);

      await Assert.That(through).IsEqualTo(7L).Because("the recovered occurrence reaches its receptor with the values it was fired with");
      await nextBuild.StopAsync(cancellationToken);
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }

  private static ScheduleDefinition _oneShot(Guid stream, string eventType, Guid truncated, DateTimeOffset at) => new() {
    StreamId = stream,
    Kind = RecurrenceKind.OneShot,
    StartAt = at,
    EventType = eventType,
    EventDataJson = JsonSerializer.Serialize(new ScheduledPrefixTruncate(truncated, ThroughVersion: 7, Archive: true),
      JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledPrefixTruncate))),
    AuthorityPrincipalId = (Guid)TrackedGuid.New(),
  };

  private static async Task<(Guid MessageId, int Reason, string Error, string Envelope)?> _deadLetterOfAsync(
      string connectionString, string messageType, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = """
      SELECT source_id, failure_reason, error_text, envelope::text
      FROM wh_dead_letters WHERE source_table = 'wh_outbox' AND message_type = @type
      """;
    command.Parameters.AddWithValue("type", messageType);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken)
      ? (reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3))
      : null;
  }

  private static IHost _buildHost(string connectionString, IStreamPrefixTruncator truncator, string generation) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = connectionString });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // Due at once instead of spread over the window that keeps a real pile from returning in one burst.
    // Nor does the recovery wait for an idle service, which a service that has just started is not: it would look again
    // ten minutes later. The first start of the later build schedules the replay either way.
    builder.Services.Configure<DeadLetterRecoveryOptions>(o => {
      o.GenerationReplayStaggerMinutes = 0;
      o.WaitForIdle = false;
    });
    // Without a publish strategy a host's outbox drain is disabled; this is what a transport package registers.
    builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres
      .AddTransportConsumer();
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    builder.Services.Replace(ServiceDescriptor.Singleton(truncator));
    builder.Services.Replace(ServiceDescriptor.Singleton<IGenerationProvider>(new FixedGeneration(generation)));
    // The type was renamed once, so its schedules fire under the name it has now (#3282), which this build reads whatever
    // name was stored. With no rename known, as for most types, an occurrence fires under the stored name.
    builder.Services.Replace(ServiceDescriptor.Singleton<IMessageTypeCatalog>(new CatalogWithNoRename()));
    return builder.Build();
  }

  /// <summary>The service's catalog, with no former name for the type the occurrences are of.</summary>
  private sealed class CatalogWithNoRename : IMessageTypeCatalog {
    private static readonly IReadOnlyList<MessageTypeCatalogEntry> _entries = [
      .. new Whizbang.Data.EFCore.Postgres.Tests.Generated.GeneratedMessageTypeCatalog().GetAll(),
      .. new Whizbang.Core.Generated.GeneratedMessageTypeCatalog().GetAll()
        .Select(static e => e.Type == typeof(ScheduledPrefixTruncate) ? e with { FormerNames = [] } : e)];

    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _entries;
  }

  private sealed class FixedGeneration(string generation) : IGenerationProvider {
    public string GetGeneration() => generation;
  }

  /// <summary>Completes when it is asked to truncate <paramref name="awaited"/>, with the version it is asked for.</summary>
  private sealed class RecordingTruncator(Guid awaited) : IStreamPrefixTruncator {
    private readonly TaskCompletionSource<long> _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<long> Called => _called.Task;

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      if (streamId == awaited) {
        _called.TrySetResult(throughVersion);
      }
      return Task.FromResult(new StreamTruncateResult("truncated", 0));
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }
}
