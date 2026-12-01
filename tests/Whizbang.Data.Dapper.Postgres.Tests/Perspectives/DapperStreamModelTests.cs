// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Policies;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>A stream's rows, folded by <see cref="DapperRowListPerspective"/>.</summary>
public sealed record DapperRowList {
  [StreamId]
  public Guid ListId { get; init; }

  public List<string> Rows { get; init; } = [];
}

public sealed record DapperRowAdded : IEvent {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

public sealed class DapperRowListPerspective : IPerspectiveFor<DapperRowList, DapperRowAdded> {
  public DapperRowList Apply(DapperRowList currentData, DapperRowAdded @event) =>
    currentData with { ListId = @event.ListId, Rows = [.. currentData.Rows, @event.Row] };
}

/// <summary>
/// The fold on read over the Dapper driver (#2640): the generated stream model reads the Dapper store's row and its
/// recorded position, then the Dapper event store's later events, and folds them. The fold uses only the store and
/// event store contracts, so a driver that serves them serves the read.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#drivers</docs>
[NotInParallel("PostgreSQL")]
public class DapperStreamModelTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_row_list";

  [Before(Test)]
  public async Task CreatePerspectiveTableAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    const string createSql = $"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (" +
        "id UUID PRIMARY KEY, " +
        "data JSONB NOT NULL, " +
        "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, " +
        "scope JSONB NOT NULL DEFAULT '{}'::jsonb, " +
        "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), " +
        "updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), " +
        "version INT NOT NULL DEFAULT 1)";
    await using var cmd = new NpgsqlCommand(createSql, conn);
    await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task GetUnscopedAsync_FoldsTheEventsAfterTheStoredRowsPosition_OntoTheRowAsync() {
    await using var provider = _compose();
    var listId = TrackedGuid.New().Value;
    var events = provider.GetRequiredService<IEventStore>();
    var first = await _appendAsync(events, listId, "a");
    _ = await _appendAsync(events, listId, "b");
    _ = await _appendAsync(events, listId, "c");
    var rows = provider.GetRequiredService<IPerspectiveStore<DapperRowList>>();
    // The row as the perspective wrote it after the first event, before the next two were applied.
    await rows.UpsertAsync(listId, new DapperRowList { ListId = listId, Rows = ["a"] }, new PerspectiveScope(), false,
      new PerspectiveMetadata { EventId = first.ToString(), EventType = "DapperRowAdded" });

    await using var scope = provider.CreateAsyncScope();
    var model = await scope.ServiceProvider.GetRequiredService<IStreamModel<DapperRowList>>().GetUnscopedAsync(listId);

    await Assert.That(model!.Rows).IsEquivalentTo(["a", "b", "c"]);
    await Assert.That((await rows.GetByStreamIdAsync(listId))!.Rows).IsEquivalentTo(["a"])
      .Because("the read writes nothing");
  }

  [Test]
  public async Task GetUnscopedAsync_OfAStreamWithNoRow_FoldsTheWholeStreamAsync() {
    await using var provider = _compose();
    var listId = TrackedGuid.New().Value;
    var events = provider.GetRequiredService<IEventStore>();
    _ = await _appendAsync(events, listId, "a");
    _ = await _appendAsync(events, listId, "b");

    await using var scope = provider.CreateAsyncScope();
    var model = await scope.ServiceProvider.GetRequiredService<IStreamModel<DapperRowList>>().GetUnscopedAsync(listId);

    await Assert.That(model!.Rows).IsEquivalentTo(["a", "b"]);
  }

  [Test]
  public async Task GetAsync_ARowOfAnotherTenant_IsNone_AndItsTenantAndGetUnscopedAsyncReadItAsync() {
    await using var provider = _compose();
    var listId = TrackedGuid.New().Value;
    var only = await _appendAsync(provider.GetRequiredService<IEventStore>(), listId, "a");
    await provider.GetRequiredService<IPerspectiveStore<DapperRowList>>().UpsertAsync(
      listId, new DapperRowList { ListId = listId, Rows = ["stored"] }, new PerspectiveScope { TenantId = "tenant-a" }, false,
      new PerspectiveMetadata { EventId = only.ToString(), EventType = "DapperRowAdded" });

    var asOther = await _readAsync(provider, "tenant-b", listId, unscoped: false);
    var unscoped = await _readAsync(provider, "tenant-b", listId, unscoped: true);
    var asOwner = await _readAsync(provider, "tenant-a", listId, unscoped: false);

    await Assert.That(asOther).IsNull().Because("the Dapper store reads the row's scope with its version, and it is not the caller's");
    await Assert.That(unscoped!.Rows).IsEquivalentTo(["stored"]);
    await Assert.That(asOwner!.Rows).IsEquivalentTo(["stored"]);
  }

  private static async Task<DapperRowList?> _readAsync(ServiceProvider provider, string tenant, Guid listId, bool unscoped) {
    ScopeContextAccessor.CurrentContext = new ScopeContext {
      Scope = new PerspectiveScope { TenantId = tenant },
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = new Dictionary<string, string>(),
    };
    try {
      await using var scope = provider.CreateAsyncScope();
      var lists = scope.ServiceProvider.GetRequiredService<IStreamModel<DapperRowList>>();
      return unscoped ? await lists.GetUnscopedAsync(listId) : await lists.GetAsync(listId);
    } finally {
      ScopeContextAccessor.CurrentContext = null;
    }
  }

  private static async Task<Guid> _appendAsync(IEventStore events, Guid listId, string row) {
    var envelope = new MessageEnvelope<DapperRowAdded> {
      MessageId = MessageId.From(TrackedGuid.New()),
      Payload = new DapperRowAdded { ListId = listId, Row = row },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
    await events.AppendAsync(listId, envelope);
    return envelope.MessageId.Value;
  }

  private ServiceProvider _compose() {
    var jsonOptions = JsonOptionsHelper.CreateOptions();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IEventStore>(new DapperPostgresEventStore(
      ConnectionFactory,
      Executor,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance));
    services.AddSingleton<IPerspectiveStore<DapperRowList>>(
      new DapperPostgresPerspectiveStore<DapperRowList>(ConnectionString, TABLE_NAME, JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    services.AddPerspectiveRunners();
    return services.BuildServiceProvider();
  }
}
