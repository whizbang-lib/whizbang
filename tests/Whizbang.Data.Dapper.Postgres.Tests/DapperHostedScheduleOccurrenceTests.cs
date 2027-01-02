// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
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
using Whizbang.Testing.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3399: a schedule created on a service registered with the Dapper driver, and nothing more, fires and reaches its
/// receptor. The host's own schedule worker claims the due schedule, the occurrence goes through the outbox, and the
/// outbox drain hands it to the receptor the driver registered: a scheduled prefix truncate calls the stream truncator
/// with the occurrence's values. Nothing here calls the claim or a receptor, and the host never registers the Postgres
/// notifications itself. The schedule's first fire is already past on the database's clock, so it is due the moment it
/// is stored, and the test waits on the truncator being called, never on time.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ScheduledPrefixTruncateReceptor.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
[Category("Integration")]
public class DapperHostedScheduleOccurrenceTests : PostgresTestBase {
  private static readonly DateTimeOffset _alreadyDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task AScheduledPrefixTruncate_IsDeliveredByTheHostedPipeline_OnADriverOnlyHostAsync(CancellationToken testToken) {
    // A hang detector for the whole test, inside its timeout: each step waits on its own signal, and nothing passes or
    // fails on elapsed time unless the test hangs, when this names the step.
    using var hang = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    hang.CancelAfter(TimeSpan.FromSeconds(200)); // review-checks:allow: a hang detector only; see the comment above
    var cancellationToken = hang.Token;
    var step = new Step { Name = "preparing the database" };
    var truncator = new RecordingTruncator();
    try {
      // Another test fixture in this assembly declares a perspective whose DDL expects pgvector.
      await using (var setup = new NpgsqlConnection(ConnectionString)) {
        await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector;");
      }

      step.Name = "starting the host";
      using var host = _buildHost(ConnectionString, truncator);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var schedules = host.Services.GetRequiredService<IScheduleManager>();
      var authority = (Guid)TrackedGuid.New();
      var stream = (Guid)TrackedGuid.New();

      step.Name = "scheduling a prefix truncate and waiting for the truncator to be called";
      await schedules.CreateAsync(PrefixTruncateSchedule.Recurring(
        "hosted-truncate-" + stream.ToString("N"), (Guid)TrackedGuid.New(), new ScheduledPrefixTruncate(stream, ThroughVersion: 7, Archive: true),
        TimeSpan.FromDays(3650), authority) with { StartAt = _alreadyDue }, cancellationToken);
      var truncated = await truncator.Called.Task.WaitAsync(cancellationToken);

      await Assert.That(truncated).IsEqualTo((stream, 7L, Disposition.Archive))
        .Because("the occurrence's stream, cut and disposition reach the truncator as scheduled");
      await host.StopAsync(cancellationToken);
    } catch (OperationCanceledException) when (hang.IsCancellationRequested && !testToken.IsCancellationRequested) {
      throw new TimeoutException($"The test hung while {step.Name}.");
    } finally {
      NpgsqlConnection.ClearAllPools();
    }
  }

  private static IHost _buildHost(string connectionString, IStreamPrefixTruncator truncator) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    // Without a publish strategy a host's outbox drain is disabled; this is what a transport package registers.
    builder.Services.AddDrainingInMemoryOutbox();
    _ = builder.Services.AddWhizbang()
      .WithRouting(static r => {
        r.Inbox.UseSharedTopic("inbox");
        r.Outbox.UseSharedTopic("inbox");
      })
      .AddTransportConsumer();
    // The driver, and nothing else of the temporal engine: what this test is about.
    builder.Services.AddWhizbangPostgres(
      connectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    // The occurrences carry no caller's token: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    // What the built-in receptor calls, recorded: the truncate itself is tested where it lives.
    builder.Services.Replace(ServiceDescriptor.Singleton(truncator));
    return builder.Build();
  }

  /// <summary>What the test is doing, for a hang's report.</summary>
  private sealed class Step {
    public required string Name { get; set; }
  }

  /// <summary>Records the first truncate it is asked for.</summary>
  private sealed class RecordingTruncator : IStreamPrefixTruncator {
    public TaskCompletionSource<(Guid Stream, long Through, Disposition Disposition)> Called { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition = Disposition.Delete, CancellationToken cancellationToken = default) {
      Called.TrySetResult((streamId, throughVersion, disposition));
      return Task.FromResult(new StreamTruncateResult("truncated", 0));
    }

    public Task<StreamTruncateResult> TruncateAsync(
        Guid streamId, long throughVersion, Disposition disposition, DestructionReason reason, CancellationToken cancellationToken = default) =>
      TruncateAsync(streamId, throughVersion, disposition, cancellationToken);
  }
}
