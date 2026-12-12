// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>One stored record of a stream, as the soft-delete tests compare them: its key, when it was deleted, and its document.</summary>
public sealed record StoredLife(Guid DeletedId, DateTimeOffset? DeletedAt, string Data);

/// <summary>
/// A per-test database holding the <see cref="LivesDbContext"/> models (#3063), with the generated runners, an in-memory
/// event store whose events are mirrored into <c>wh_event_store</c> (so a snapshot can be placed), and raw reads of the
/// records a stream has.
/// </summary>
public sealed class LivesDatabase : IAsyncDisposable {
  /// <summary>The order perspective's runner name.</summary>
  public const string ORDERS = "Whizbang.Data.EFCore.Postgres.Tests.LivesOrders";

  /// <summary>The ticket perspective's runner name.</summary>
  public const string TICKETS = "Whizbang.Data.EFCore.Postgres.Tests.LivesTickets";

  /// <summary>The order perspective's store table.</summary>
  public const string ORDER_TABLE = "wh_per_lives_order__store";

  /// <summary>The ticket perspective's store table.</summary>
  public const string TICKET_TABLE = "wh_per_lives_ticket__store";

  private readonly Dictionary<Guid, long> _versions = [];
  private long _sequence;

  private LivesDatabase(string name, string connectionString) {
    Name = name;
    ConnectionString = connectionString;
  }

  /// <summary>The database's name.</summary>
  public string Name { get; }

  /// <summary>The database's connection string.</summary>
  public string ConnectionString { get; }

  /// <summary>The events every runner reads.</summary>
  public InMemoryEventStore Events { get; } = new();

  /// <summary>Creates the database and initializes the context's schema; opens the lives gate unless told not to.</summary>
  /// <param name="label">A label for the database's name.</param>
  /// <param name="openLivesGate">Whether every live instance is taken to support lives, as once a rolling deploy is over.</param>
  /// <returns>The database.</returns>
  public static async Task<LivesDatabase> CreateAsync(string label, bool openLivesGate = true) {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync(label);
    var lives = new LivesDatabase(database.Name, database.ConnectionString);
    await using (var context = lives.Context()) {
      await context.EnsureWhizbangDatabaseInitializedAsync();
    }
    if (openLivesGate) {
      await lives.ExecuteAsync("""
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
        VALUES ('perspective_lives', '1', 'integer', 'test: every live instance keeps perspective lives', NOW(), 'test')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1'
        """);
    }
    return lives;
  }

  /// <summary>A context over the database.</summary>
  public LivesDbContext Context() => new(
    new DbContextOptionsBuilder<LivesDbContext>()
      .UseNpgsql(ConnectionString)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  /// <summary>The services a runner resolves: the perspectives, the context and the generated store registrations.</summary>
  /// <param name="configure">Further registrations, such as a snapshot store.</param>
  public ServiceProvider Services(Action<IServiceCollection>? configure = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped(_ => Context());
    services.AddSingleton<LivesOrders>();
    services.AddSingleton<LivesTickets>();
    ModelRegistrationRegistry.InvokeRegistration(services, typeof(LivesDbContext), new PostgresUpsertStrategy());
    configure?.Invoke(services);
    return services.BuildServiceProvider();
  }

  /// <summary>
  /// An event stored on its stream in stream order, with a commit sequence and a business time a minute after the last,
  /// and mirrored into <c>wh_event_store</c> so a snapshot taken at it can be placed.
  /// </summary>
  public async Task<MessageEnvelope<IEvent>> StoreAsync(Guid streamId, IEvent payload) {
    var version = _versions[streamId] = _versions.GetValueOrDefault(streamId) + 1;
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = ServiceInstanceInfo.Unknown,
        Timestamp = DateTimeOffset.UnixEpoch.AddDays(1).AddMinutes(++_sequence),
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      LocalStreamVersion = version,
      LocalCommitSequence = _sequence
    };
    await Events.AppendAsync(streamId, envelope);
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at) "
      + "VALUES (@e, @s, @s, 'Lives', 'Lives.Event, Test', @v, NOW()) ON CONFLICT DO NOTHING", connection);
    command.Parameters.AddWithValue("e", envelope.MessageId.Value);
    command.Parameters.AddWithValue("s", streamId);
    command.Parameters.AddWithValue("v", version);
    await command.ExecuteNonQueryAsync();
    return envelope;
  }

  /// <summary>Every record of the stream, ordered by key: the live one first (the all-zero key), then the deleted ones.</summary>
  public async Task<IReadOnlyList<StoredLife>> LivesAsync(string table, Guid streamId) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      $"SELECT deleted_id, deleted_at, data::text FROM {table} WHERE id = @id ORDER BY deleted_id", connection);
    command.Parameters.AddWithValue("id", streamId);
    await using var reader = await command.ExecuteReaderAsync();
    var lives = new List<StoredLife>();
    while (await reader.ReadAsync()) {
      lives.Add(new StoredLife(
        reader.GetGuid(0),
        await reader.IsDBNullAsync(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
        reader.GetString(2)));
    }
    return lives;
  }

  /// <summary>Runs a statement against the database.</summary>
  public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    await command.ExecuteNonQueryAsync();
  }

  /// <summary>Reads one value.</summary>
  public async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is null or DBNull ? default : (T)result;
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() => await PerTestDatabaseFactory.DropAsync(Name);
}
