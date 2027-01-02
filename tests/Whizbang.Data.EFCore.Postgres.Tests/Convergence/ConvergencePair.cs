// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// One origin and consumer pair under the convergence harness (#3010): two real stores and the real integrity receptors
/// between them (<see cref="TwoServiceHarness"/>), the clock the consumer's mechanisms read, the event types the consumer
/// consumes, and the capture of what the engine logged.
/// </summary>
internal sealed class ConvergencePair : IAsyncDisposable {
  /// <summary>Where every pair's clock starts. The day itself carries no meaning.</summary>
  public static readonly DateTimeOffset Start = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

  private ConvergencePair(string name, TwoServiceHarness harness, ConvergenceClock clock, ConvergenceSkewedClock originClock,
      IReadOnlyList<string> consumedTypes, ConvergenceLogs logs) {
    Name = name;
    Harness = harness;
    Clock = clock;
    OriginClock = originClock;
    ConsumedTypes = consumedTypes;
    Logs = logs;
  }

  /// <summary>The pair's name in the report: the shape it reproduces, never a service's name.</summary>
  public string Name { get; }

  /// <summary>The two services.</summary>
  public TwoServiceHarness Harness { get; }

  /// <summary>The consumer's clock.</summary>
  public ConvergenceClock Clock { get; }

  /// <summary>#3010: the origin's clock: the consumer's, moved by the skew a capability sets.</summary>
  public ConvergenceSkewedClock OriginClock { get; }

  /// <summary>The event types the consumer consumes from the origin, as stored.</summary>
  public IReadOnlyList<string> ConsumedTypes { get; }

  /// <summary>What the engine logged.</summary>
  public ConvergenceLogs Logs { get; }

  /// <summary>The cycle the runner is in; maintenance steps see it as their pass.</summary>
  public int Cycle { get; set; }

  /// <summary>
  /// #3246: the origin receives, on this release, what the consumer sends back, so its store must end holding none of its
  /// own events as received from the consumer: the census names any it holds (<see cref="BlockerKind.OwnEventHeldAsReceived"/>).
  /// Off for a pair whose history models copies an earlier release stored there.
  /// </summary>
  public bool OwnHistoryStaysOwn { get; set; }

  /// <summary>#3045: the CONFIRMED gap warnings logged for a window the consumer held completely (<see cref="ConvergenceGapAlarms"/>).</summary>
  public List<string> FalseGapAlarms { get; } = [];

  /// <summary>
  /// #3044: events a scenario damaged on the consumer from outside the engine (a manual cleanup, a lost write), whose
  /// deduplication rows outlive them by construction. Every other deduplication row of an event the consumer does not hold
  /// is one the engine left (<see cref="ConvergenceCensus.RememberedButNotHeldAsync"/>).
  /// </summary>
  public HashSet<Guid> ExternalDamage { get; } = [];

  private readonly Dictionary<(string Side, Type Step), Whizbang.Core.Workers.IMaintenanceStep> _steps = [];

  /// <summary>One side's instance of a maintenance step, made once and kept for the pair's life, as a host keeps it.</summary>
  public Whizbang.Core.Workers.IMaintenanceStep StepFor(string side, Type step, Func<Whizbang.Core.Workers.IMaintenanceStep> make) {
    if (!_steps.TryGetValue((side, step), out var instance)) {
      instance = make();
      _steps[(side, step)] = instance;
    }
    return instance;
  }

  /// <summary>
  /// #3010: one side restarts (or is redeployed with the same build): its services, receptors and workers are built again,
  /// and the maintenance steps it keeps for its life are made again, so nothing it held in memory survives.
  /// </summary>
  public async Task RestartAsync(string side) {
    if (side == "origin") {
      await Harness.RestartOriginAsync();
    } else {
      await Harness.RestartConsumerAsync();
    }
    foreach (var key in _steps.Keys.Where(k => k.Side == side).ToList()) {
      _ = _steps.Remove(key);
    }
  }

  /// <summary>
  /// #2994: the fleet a rolling upgrade leaves: an instance of this build is live on each side, so the cycle's stream order
  /// gate (<see cref="Whizbang.Data.Postgres.StreamOrderGateStep"/>) latches rule 2, origin stream version first, on its
  /// first run, over history written under rule 1.
  /// </summary>
  public async Task UpgradeTheFleetAsync() {
    foreach (var store in new[] { Harness.Origin, Harness.Consumer }) {
      if (!await Harness.RecordThisBuildsHeartbeatAsync(store)) {
        throw new InvalidOperationException($"the {store.Name}'s store refused the heartbeat of an instance of this build");
      }
    }
  }

  /// <summary>#2994: the sides whose store decides stream positions by rule 2 (origin stream version first).</summary>
  public async Task<IReadOnlyList<string>> SidesOrderingByOriginStreamVersionAsync() {
    var sides = new List<string>();
    foreach (var store in new[] { Harness.Origin, Harness.Consumer }) {
      if (await TwoServiceHarness.CountAsync(store,
            "SELECT count(*) FROM wh_settings WHERE setting_key = 'stream_order_rule' AND setting_value = '2'") > 0) {
        sides.Add(store.Name);
      }
    }
    return sides;
  }

  /// <summary>
  /// Provisions a pair: the consumer over the test's own store, the origin over a store of its own. The integrity options
  /// are the shipped defaults with automatic repair on, except where a default is a wait the database measures on its own
  /// clock (<c>NOW()</c>), which no injected clock can move: those are zero, which on a cycle a day long is what the default
  /// gives (every such wait is shorter than a day). <paramref name="configure"/> runs last. With
  /// <paramref name="objectArchives"/>, each side archives to an object store of its own.
  /// <paramref name="catalog"/> is the message-type catalog both services register.
  /// </summary>
  public static async Task<ConvergencePair> CreateAsync(
      string name, string consumerConnectionString, DbContextOptions<WorkCoordinationDbContext> consumerOptions,
      IReadOnlyList<string> consumedTypes, Action<StreamIntegrityOptions>? configure = null, bool objectArchives = false,
      IReadOnlyList<Type>? declaredEphemeral = null, bool consumerKeepsOnlyConsumed = false,
      Whizbang.Core.IMessageTypeCatalog? catalog = null) {
    RequireOwnedByTheOrigin(consumedTypes, OriginOwnedDomains);
    var clock = new ConvergenceClock(Start);
    var originClock = new ConvergenceSkewedClock(clock);
    var logs = new ConvergenceLogs();
    var defaults = new StreamIntegrityOptions();
    var harness = await TwoServiceHarness.CreateAsync(consumerConnectionString, consumerOptions, [], consumedTypes,
      consumerClock: clock, repairDrainEnabled: true,
      configure: o => {
        o.MaxRepairAttemptsPerBucket = defaults.MaxRepairAttemptsPerBucket;
        configure?.Invoke(o);
      },
      loggerFactory: logs, engine: Engine(clock, originClock) with {
        ObjectArchives = objectArchives,
        Catalog = declaredEphemeral is { Count: > 0 } ephemeral ? new DeclaredCatalog(ephemeral) : catalog,
        ConsumerKeepsOnlyConsumed = consumerKeepsOnlyConsumed,
      });
    return _watched(new ConvergencePair(name, harness, clock, originClock, consumedTypes, logs));
  }

  /// <summary>
  /// The whole engine, on both sides (#3010): the origin's clock (the pair's, or <paramref name="originClock"/>, which a
  /// capability may skew), the maintenance steps' services, the wire through the integrity delivery queue, and the origin
  /// owning the contracts' domain, which its checkpoints announce as a deployed origin's do.
  /// </summary>
  public static TwoServiceEngine Engine(ConvergenceClock clock, TimeProvider? originClock = null) =>
    new(originClock ?? clock, Maintenance: true, DeferDeliveries: true, OriginOwnedDomains: OriginOwnedDomains,
      WriterHops: true);

  /// <summary>The domains the live origin owns: the contracts' namespace.</summary>
  public static IReadOnlyList<string> OriginOwnedDomains { get; } = [typeof(ItemStarted).Namespace!];

  /// <summary>
  /// Refuses a pair whose consumer consumes a type outside the origin's owned domains, naming the types. An origin with
  /// owned domains reports only the types inside them (#2814), so the consumer would compare nothing for such a type and a
  /// run over it would converge whatever the engine does (#3236: an era written with a contract outside the namespace).
  /// </summary>
  internal static void RequireOwnedByTheOrigin(IReadOnlyList<string> consumedTypes, IReadOnlyList<string> ownedDomains) {
    List<string> unowned = [.. consumedTypes.Where(t => !ownedDomains.Any(d =>
      t.Split(',')[0].Trim().StartsWith(d + ".", StringComparison.Ordinal)))];
    if (unowned.Count > 0) {
      throw new InvalidOperationException(
        $"The origin owns {string.Join(", ", ownedDomains)} and reports no type outside it, so the consumer would compare "
        + $"nothing for {string.Join(", ", unowned)}: declare the contract in the convergence namespace.");
    }
  }

  /// <summary>
  /// Provisions a pair from a convergence snapshot (<see cref="ConvergenceSnapshot"/>): the origin's and the consumer's
  /// exports are loaded into fresh stores before the services are built over them, and the consumer consumes every type it
  /// holds from the origin.
  /// </summary>
  public static async Task<ConvergencePair> FromSnapshotAsync(
      string name, string consumerConnectionString, DbContextOptions<WorkCoordinationDbContext> consumerOptions,
      string originSnapshot, string consumerSnapshot, Action<StreamIntegrityOptions>? configure = null) {
    var originId = ConvergenceSnapshot.ServiceIdOf(originSnapshot);
    var consumedTypes = new List<string>();
    // The replayed origin owns the namespaces of the types it wrote, as the live origin owns its contracts' namespace: an
    // origin with owned domains reports only the types in them (#2814), so ownership that misses a renamed type would
    // leave it out of every answer and let the consumer seal a window it never compared.
    var owned = new List<string>();
    var clock = new ConvergenceClock(Start);
    var originClock = new ConvergenceSkewedClock(clock);
    var logs = new ConvergenceLogs();
    var defaults = new StreamIntegrityOptions();
    var harness = await TwoServiceHarness.CreateAsync(consumerConnectionString, consumerOptions, [], consumedTypes,
      consumerClock: clock, repairDrainEnabled: true,
      configure: o => {
        o.MaxRepairAttemptsPerBucket = defaults.MaxRepairAttemptsPerBucket;
        configure?.Invoke(o);
      },
      loggerFactory: logs,
      loadStores: async (origin, consumer) => {
        await ConvergenceSnapshot.LoadAsync(origin, originSnapshot);
        await ConvergenceSnapshot.LoadAsync(consumer, consumerSnapshot);
        await using var conn = await IntegrityServiceNode.OpenAsync(consumer);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT event_type::text FROM wh_event_store WHERE origin_service_id = @o ORDER BY 1";
        cmd.Parameters.AddWithValue("o", originId);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
          consumedTypes.Add(reader.GetString(0));
        }
        owned.AddRange(await _namespacesWrittenByAsync(origin));
      },
      engine: Engine(clock, originClock) with { OriginOwnedDomains = owned });
    return _watched(new ConvergencePair(name, harness, clock, originClock, consumedTypes, logs));
  }

  /// <summary>#3045: every pair's gap warnings are judged as they are logged.</summary>
  private static ConvergencePair _watched(ConvergencePair pair) {
    ConvergenceGapAlarms.Watch(pair);
    return pair;
  }

  /// <inheritdoc />
  public ValueTask DisposeAsync() => Harness.DisposeAsync();

  /// <summary>The namespaces of the event types a loaded store wrote itself (stored with no origin).</summary>
  private static async Task<List<string>> _namespacesWrittenByAsync(TwoServiceStore store) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT DISTINCT regexp_replace(split_part(event_type, ',', 1), '\.[^.]*$', '')
      FROM wh_event_store WHERE origin_service_id IS NULL ORDER BY 1
      """;
    var namespaces = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      namespaces.Add(reader.GetString(0));
    }
    return namespaces;
  }

  /// <summary>A catalog declaring the given types ephemeral, as the generator writes their entries.</summary>
  private sealed class DeclaredCatalog(IReadOnlyList<Type> ephemeral) : Whizbang.Core.IMessageTypeCatalog {
    public IReadOnlyList<Whizbang.Core.MessageTypeCatalogEntry> GetAll() => [.. ephemeral.Select(t =>
      new Whizbang.Core.MessageTypeCatalogEntry(t, Whizbang.Core.TypeNameFormatter.FormatClrTypeName(t), "event", null) {
        Ephemeral = new Whizbang.Core.Attributes.EphemeralInfo(default, default),
      })];
  }
}
