// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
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
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Workers;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A scheduled erasure through a service started the way a consumer starts it (#3009): the host's own schedule worker
/// claims the due schedule, the occurrence goes through the outbox, the built-in receptor (registered by the driver, with
/// nothing registered by hand) receives it from the hosted pipeline, and the subject's keys are destroyed, recorded as
/// scheduled. Nothing here calls the claim, the receptor or the eraser.
/// </summary>
/// <remarks>
/// The temporal engine decides what is due on the database's clock, so the test does not move it: the scheduler runs on
/// a clock of the test's, set where its future is already the database's past. The schedule is therefore due the moment
/// it is stored, and the test waits on the erasure itself, never on time.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ScheduledSubjectErasureReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
[Category("Integration")]
[Category("Postgres")]
public class HostedScheduledErasureTests {
  /// <summary>The scheduler's clock: thirty days after it is still long before the database's now.</summary>
  private static readonly DateTimeOffset _serviceNow = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Timeout(300_000)]
  public async Task TheHostsScheduleWorker_FiresTheOccurrence_ThePipelineDeliversIt_AndTheSubjectIsErasedAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync();
    var service = await PerTestDatabaseFactory.CreateAsync("hosted");
    var keys = await PerTestDatabaseFactory.CreateAsync("hostedkeys");
    var erased = new ErasureSignal();
    try {
      using var host = _buildHost(service.ConnectionString, keys.ConnectionString, erased);
      await host.StartAsync(cancellationToken);
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var subject = (Guid)TrackedGuid.New();
      SubjectKeyRef personal = new(subject, DataClass.PersonalData);
      SubjectKeyRef financial = new(subject, DataClass.Financial);
      var store = host.Services.GetRequiredService<ISubjectKeyStore>();
      await store.GetOrCreateManyAsync([personal, financial], cancellationToken);
      // Every outbox publish the host reports: by the time the occurrence's row is published, the receptor has run, or
      // never will.
      var published = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
      host.Services.GetHostedWorkers().OfType<OutboxDrainWorker>().Single().OnOutboxMessagePublished +=
        message => published.Writer.TryWrite(message.MessageId);

      var pending = await host.Services.GetRequiredService<ISubjectErasureScheduler>()
        .ScheduleSubjectClassAsync(subject, DataClass.PersonalData, _serviceNow.AddDays(30), (Guid)TrackedGuid.New(), cancellationToken);
      var occurrencePublishedFirst = false;
      while (!erased.Task.IsCompleted && !occurrencePublishedFirst) {
        var next = published.Reader.ReadAsync(cancellationToken).AsTask();
        if (await Task.WhenAny(erased.Task, next).WaitAsync(cancellationToken) == next) {
          occurrencePublishedFirst = !erased.Task.IsCompleted
            && await _isOccurrenceOfAsync(service.ConnectionString, pending.Id, await next, cancellationToken);
        }
      }

      await Assert.That(occurrencePublishedFirst).IsFalse()
        .Because("the hosted pipeline hands the fired occurrence to the built-in receptor before it reports the outbox row published");
      var selector = await erased.Task;
      await Assert.That(selector.Origin).IsEqualTo(SubjectErasureOrigin.Scheduled);
      await Assert.That(selector.Level).IsEqualTo(SubjectErasureLevel.Class);
      await Assert.That(await store.DescribeAsync(SubjectKeySelector.ForSubject(subject), cancellationToken)).IsEquivalentTo([financial])
        .Because("the scheduled class is erased and the subject's other class is kept");
      var entry = (await store.ReadErasuresAsync(0, 10, cancellationToken)).Single();
      await Assert.That(entry.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Scheduled);
      await Assert.That(entry.Removed).IsEquivalentTo([personal]);
      await Assert.That(await host.Services.GetRequiredService<ISubjectErasureScheduler>().ListAsync(cancellationToken: cancellationToken))
        .IsEmpty().Because($"the one-shot {pending.Id} fired and is no longer pending");
      var progress = await host.Services.GetRequiredService<SubjectErasureFollower>().PollAsync(cancellationToken);
      await Assert.That(progress.Cursor).IsEqualTo(1L);
      await using (var connection = new NpgsqlConnection(service.ConnectionString)) {
        await connection.OpenAsync(cancellationToken);
        await using var tombstone = new NpgsqlCommand("SELECT origin FROM wh_subject_erasure_tombstones", connection);
        await Assert.That((string)(await tombstone.ExecuteScalarAsync(cancellationToken))!).IsEqualTo("scheduled");
      }

      await host.StopAsync(cancellationToken);
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(service.Name);
      await PerTestDatabaseFactory.DropAsync(keys.Name);
    }
  }

  // Whether the published outbox message is the occurrence the schedule fired, by the engine's run log.
  private static async Task<bool> _isOccurrenceOfAsync(string connectionString, Guid scheduleId, Guid messageId, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM wh_schedule_runs WHERE schedule_id = $1 AND occurrence_id = $2)", connection);
    command.Parameters.AddWithValue(scheduleId);
    command.Parameters.AddWithValue(messageId);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private static IHost _buildHost(string serviceConnection, string keyConnection, ErasureSignal erased) {
    // Production, as a deployed service runs, whatever DOTNET_ENVIRONMENT the machine running the test has.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = serviceConnection });
    builder.Logging.ClearProviders();
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    builder.Services.AddSingleton<ITransport>(new InProcessTransport());
    // The scheduler on the test's clock (see the class remarks), and the service's eraser reporting each erasure it
    // makes. Both are registered first, so the turnkey registrations below keep them.
    var serviceClock = new ErasureClock(_serviceNow);
    builder.Services.AddSingleton<ISubjectErasureScheduler>(sp => new SubjectErasureScheduler(
      sp.GetRequiredService<IScheduleManager>(), sp.GetRequiredService<IPendingSubjectErasureCatalog>(), serviceClock));
    builder.Services.AddSingleton<ISubjectEraser>(sp => new SignalingEraser(new SubjectEraser(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetService<ISubjectStreamLocator>(), sp.GetService<Whizbang.Core.Signals.ISignalBus>(),
      sp.GetRequiredService<SubjectDataProtectionMetrics>()), erased));
    _ = builder.Services.AddWhizbang().WithEFCore<ProtectedDrainDbContext>().WithDriver.Postgres;
    builder.Services.AddWhizbangSubjectKeyDatabase(options => {
      options.ConnectionString = keyConnection;
      options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    // The occurrence carries no caller: allowed, as a test host with no authentication allows it.
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    return builder.Build();
  }

  /// <summary>Completes with the selector of the first erasure the service makes.</summary>
  private sealed class ErasureSignal {
    private readonly TaskCompletionSource<SubjectKeySelector> _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<SubjectKeySelector> Task => _signal.Task;

    public void Set(SubjectKeySelector selector) => _signal.TrySetResult(selector);
  }

  /// <summary>The service's eraser, reporting each erasure once it is made.</summary>
  private sealed class SignalingEraser(ISubjectEraser inner, ErasureSignal erased) : ISubjectEraser {
    public ValueTask<SubjectErasureResult> EraseSubjectAsync(Guid subject, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectAsync(subject, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectClassAsync(Guid subject, string dataClass, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectClassAsync(subject, dataClass, dryRun, cancellationToken);

    public ValueTask<SubjectErasureResult> EraseSubjectPurposeAsync(
        Guid subject, string dataClass, string purpose, bool dryRun = false, CancellationToken cancellationToken = default) =>
      inner.EraseSubjectPurposeAsync(subject, dataClass, purpose, dryRun, cancellationToken);

    public async ValueTask<SubjectErasureResult> EraseManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
      var result = await inner.EraseManyAsync(selector, dryRun, cancellationToken);
      erased.Set(selector);
      return result;
    }
  }
}
