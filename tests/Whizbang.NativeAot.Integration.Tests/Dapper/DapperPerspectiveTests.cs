// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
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
/// The Dapper PostgreSQL driver end to end under native AOT (#3121, #3136): schema initialization, events stored
/// through the work coordinator into the event store and outbox, the perspective worker claiming and applying them,
/// and the stored model read back, strong id included.
/// </summary>
/// <remarks>
/// The events are stored through the coordinator, and their outbox copies marked sent, rather than published through
/// the dispatcher: with no transport, a published event's outbox row waits to be claimed, and the Dapper coordinator
/// claims perspective work only (its <c>ClaimWorkAsync</c> refuses outbox and inbox rows), so every claim would fail
/// and the perspective would never run. The JIT suite's turnkey test (DapperTurnkeyPerspectiveTests) does the same.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
public class DapperPerspectiveTests {
  [Test]
  public async Task StoredEvents_AreAppliedByThePerspective_AndReadBackAsync(CancellationToken cancellationToken) {
    await using var database = await NativePostgres.CreateDatabaseAsync(cancellationToken);

    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var builder = Host.CreateApplicationBuilder();
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddWhizbang();
    builder.Services.AddWhizbangPostgres(
      database.ConnectionString,
      jsonOptions,
      initializeSchema: true,
      perspectiveEntries: global::Whizbang.Generated.PerspectiveSchemas.Entries);
    using var host = builder.Build();
    await host.StartAsync(cancellationToken);
    try {
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var streamId = Guid.CreateVersion7();
      var ticket = NativeTicketId.From(Guid.CreateVersion7());
      var closedId = Guid.CreateVersion7();
      var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var signaler = host.Services.GetRequiredService<IPerspectiveSyncSignaler>();
      using var subscription = signaler.Subscribe(typeof(NativeTicketPerspective), signal => {
        if (signal.StreamId == streamId && signal.LastEventId == closedId) {
          closed.TrySetResult();
        }
      });

      var instance = host.Services.GetRequiredService<IServiceInstanceProvider>().ToInfo();
      var openedId = Guid.CreateVersion7();
      var coordinator = host.Services.GetRequiredService<IWorkCoordinator>();
      await coordinator.StoreOutboxMessagesAsync(
        [
          _event(openedId, streamId, new NativeTicketOpened(streamId, ticket, "printer is on fire"), jsonOptions, instance),
          _event(closedId, streamId, new NativeTicketClosed(streamId, "extinguished"), jsonOptions, instance),
        ],
        partitionCount: 100,
        cancellationToken);
      // The outbox copies are sent, so the claim finds only the perspective work.
      await coordinator.FlushCompletionsAsync(new FlushCompletionsRequest(OutboxIds: [openedId, closedId]), cancellationToken);

      await closed.Task.WaitAsync(cancellationToken);

      NativeTicketModel? row;
      await using (var scope = host.Services.CreateAsyncScope()) {
        row = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<NativeTicketModel>>()
          .GetByStreamIdAsync(streamId, cancellationToken);
      }

      await Assert.That(row).IsNotNull();
      await Assert.That(row!.Status).IsEqualTo("Closed");
      await Assert.That(row.Ticket).IsEqualTo(ticket);
      await Assert.That(row.Title).IsEqualTo("printer is on fire");
      await Assert.That(row.Resolution).IsEqualTo("extinguished");
    } finally {
      await host.StopAsync(CancellationToken.None);
    }
  }

  // An event as the outbox stores it, its payload written through the combined options' generated metadata.
  private static OutboxMessage _event<TEvent>(
      Guid messageId, Guid streamId, TEvent payload, JsonSerializerOptions jsonOptions, ServiceInstanceInfo instance)
      where TEvent : notnull {
    var payloadElement = JsonSerializer.SerializeToElement(payload, jsonOptions.GetTypeInfo(typeof(TEvent)));
    List<MessageHop> hops = [
      new MessageHop {
        ServiceInstance = instance,
        Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "*", UserId = "system" }),
      },
    ];
    return new OutboxMessage {
      MessageId = messageId,
      Destination = null,
      Envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), payloadElement, hops),
      EnvelopeType = TypeNameFormatter.Format(typeof(MessageEnvelope<TEvent>)),
      MessageType = TypeNameFormatter.Format(typeof(TEvent)),
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = hops },
      Scope = new PerspectiveScope { TenantId = "*", UserId = "system" },
      StreamId = streamId,
      IsEvent = true,
    };
  }
}
