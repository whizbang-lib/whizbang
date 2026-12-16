// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Serialization;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.NativeAot.Integration.Tests.Infrastructure;

namespace Whizbang.NativeAot.Integration.Tests.Dapper;

/// <summary>A strong id the stored model and its events carry.</summary>
[WhizbangId]
public readonly partial struct NativeTicketId;

/// <summary>Opens a ticket.</summary>
public sealed record NativeTicketOpened([property: StreamId] Guid TicketId, NativeTicketId Ticket, string Title) : IEvent;

/// <summary>Closes a ticket.</summary>
public sealed record NativeTicketClosed([property: StreamId] Guid TicketId, string Resolution) : IEvent;

/// <summary>The stored form of a ticket.</summary>
public sealed record NativeTicketModel {
  [StreamId]
  public Guid TicketId { get; init; }
  public NativeTicketId Ticket { get; init; }
  public string Title { get; init; } = "";
  public string Status { get; init; } = "";
  public string? Resolution { get; init; }
}

/// <summary>Folds the ticket events into <see cref="NativeTicketModel"/>.</summary>
public sealed class NativeTicketPerspective : IPerspectiveFor<NativeTicketModel, NativeTicketOpened, NativeTicketClosed> {
  public NativeTicketModel Apply(NativeTicketModel currentData, NativeTicketOpened @event) =>
    currentData with { TicketId = @event.TicketId, Ticket = @event.Ticket, Title = @event.Title, Status = "Open" };

  public NativeTicketModel Apply(NativeTicketModel currentData, NativeTicketClosed @event) =>
    currentData with { Status = "Closed", Resolution = @event.Resolution };
}

/// <summary>
/// The Dapper PostgreSQL driver end to end under native AOT (#3121): schema initialization, events published through
/// the dispatcher into the event store and outbox, the perspective worker claiming and applying them, and the stored
/// model read back, strong id included.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
public class DapperPerspectiveTests {
  [Test]
  public async Task PublishedEvents_AreAppliedByThePerspective_AndReadBackAsync(CancellationToken cancellationToken) {
    await using var database = await NativePostgres.CreateDatabaseAsync(cancellationToken);

    var builder = Host.CreateApplicationBuilder();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddWhizbang();
    builder.Services.AddWhizbangPostgres(
      database.ConnectionString,
      JsonContextRegistry.CreateCombinedOptions(),
      initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    using var host = builder.Build();
    await host.StartAsync(cancellationToken);
    try {
      var streamId = Guid.CreateVersion7();
      var ticket = NativeTicketId.From(Guid.CreateVersion7());
      var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var signaler = host.Services.GetRequiredService<IPerspectiveSyncSignaler>();
      using var subscription = signaler.Subscribe(typeof(NativeTicketPerspective), _ => closed.TrySetResult());

      var dispatcher = host.Services.GetRequiredService<IDispatcher>();
      await dispatcher.PublishAsync(new NativeTicketOpened(streamId, ticket, "printer is on fire"));
      await dispatcher.PublishAsync(new NativeTicketClosed(streamId, "extinguished"));

      NativeTicketModel? row = null;
      while (row?.Status != "Closed") {
        var signal = closed.Task;
        await using (var scope = host.Services.CreateAsyncScope()) {
          row = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<NativeTicketModel>>()
            .GetByStreamIdAsync(streamId, cancellationToken);
        }
        if (row?.Status != "Closed") {
          await signal.WaitAsync(cancellationToken);
          closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
      }

      await Assert.That(row.Ticket).IsEqualTo(ticket);
      await Assert.That(row.Title).IsEqualTo("printer is on fire");
      await Assert.That(row.Resolution).IsEqualTo("extinguished");
    } finally {
      await host.StopAsync(CancellationToken.None);
    }
  }
}
