// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The maintenance step that writes each superseding type's resolved layout where the superseded-event reaper reads it
/// (#2435): under the type's stored name and each of its former names, writing only what differs.
/// </summary>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/SupersedeLayoutStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SupersedeLayoutStepTests : EFCoreTestBase {
  public sealed record StepProbeKept;
  public sealed record StepProbeRemoved;
  public sealed record StepProbeWhole;

  private static readonly Type[] _types = [typeof(StepProbeKept), typeof(StepProbeRemoved), typeof(StepProbeWhole)];

  private static SupersedeLayout _declared(Type type) {
    if (type == typeof(StepProbeKept)) {
      return SupersedeLayout.EnvelopeOnly;
    }
    return type == typeof(StepProbeRemoved) ? SupersedeLayout.RemoveOlder : SupersedeLayout.Default;
  }

  [Test]
  public async Task Sync_WritesEachTypesLayoutUnderItsStoredName_AndNothingWhenTheTableAlreadyHoldsThemAsync() {
    var logs = new ListLogger();
    var step = new SupersedeLayoutStep(logs);
    await using var services = _services(SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), _types, _declared));

    var first = await step.SyncAsync(services, CancellationToken.None);
    var second = await step.SyncAsync(services, CancellationToken.None);

    await Assert.That(first).IsEqualTo(3);
    await Assert.That(second).IsEqualTo(0).Because("a cycle that finds the table as the service resolved it writes nothing");
    await Assert.That(await _storedAsync()).IsEquivalentTo(new Dictionary<string, short> {
      [TypeNameFormatter.Format(typeof(StepProbeKept))] = 3,
      [TypeNameFormatter.Format(typeof(StepProbeRemoved))] = 5,
      [TypeNameFormatter.Format(typeof(StepProbeWhole))] = 0,
    }).Because("a type on the default is written too, so the table says what every superseding type resolved to");
    await Assert.That(logs.Entries.Count(e => e.Level == LogLevel.Information)).IsEqualTo(1)
      .Because("only a cycle that changed the stored layouts says so");
  }

  [Test]
  public async Task Sync_AChangedConfiguration_RewritesOnlyTheTypeItChanged_AndRemovesATypeNoLongerSupersedingAsync() {
    var step = new SupersedeLayoutStep(new ListLogger());
    await using (var before = _services(SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), _types, _declared))) {
      await step.SyncAsync(before, CancellationToken.None);
    }
    var options = new SupersedingLayoutOptions();
    options.Types[TypeNameFormatter.FormatClrTypeName(typeof(StepProbeWhole))] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };
    Type[] remaining = [typeof(StepProbeKept), typeof(StepProbeWhole)];
    await using var after = _services(SupersedeLayouts.Resolve(options, remaining, _declared));

    var changed = await step.SyncAsync(after, CancellationToken.None);

    await Assert.That(changed).IsEqualTo(2).Because("one layout changed by configuration, and one type is no longer superseding");
    await Assert.That(await _storedAsync()).IsEquivalentTo(new Dictionary<string, short> {
      [TypeNameFormatter.Format(typeof(StepProbeKept))] = 3,
      [TypeNameFormatter.Format(typeof(StepProbeWhole))] = 3,
    });
  }

  [Test]
  public async Task StoredLayouts_ListATypeUnderItsFormerNamesToo_AndANameTwoTypesClaimOnceAsync() {
    var layouts = SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), [typeof(StepProbeKept), typeof(StepProbeRemoved)], _declared);
    var catalog = new FixedCatalog(
      new MessageTypeCatalogEntry(typeof(StepProbeKept), TypeNameFormatter.FormatClrTypeName(typeof(StepProbeKept)), "event", null) {
        FormerNames = ["MyApp.Old.KeptBefore", "MyApp.Old.Shared"],
      },
      new MessageTypeCatalogEntry(typeof(StepProbeRemoved), TypeNameFormatter.FormatClrTypeName(typeof(StepProbeRemoved)), "event", null) {
        FormerNames = ["MyApp.Old.Shared"],
      });

    var (names, numbers) = SupersedeLayoutStep.StoredLayouts(layouts, catalog);
    var stored = names.Zip(numbers).ToDictionary(p => p.First, p => p.Second);

    await Assert.That(stored[TypeNameFormatter.Format(typeof(StepProbeKept))]).IsEqualTo((short)3);
    await Assert.That(stored[TypeNameFormatter.FormatFormerName(typeof(StepProbeKept), "MyApp.Old.KeptBefore")]).IsEqualTo((short)3)
      .Because("an older copy stored under a former name is treated by its type's layout");
    await Assert.That(stored[TypeNameFormatter.FormatFormerName(typeof(StepProbeKept), "MyApp.Old.Shared")]).IsEqualTo((short)3)
      .Because("a name two types claim keeps the first, in the resolved order");
    await Assert.That(stored[TypeNameFormatter.Format(typeof(StepProbeRemoved))]).IsEqualTo((short)5);
    await Assert.That(names.Length).IsEqualTo(4);
    await Assert.That(SupersedeLayoutStep.StoredLayouts(layouts, null).Names.Length).IsEqualTo(2);
  }

  [Test]
  public async Task Sync_WithNoResolvedLayoutsRegistered_ResolvesThemFromTheOptions_OrTheDefaultsAsync() {
    var step = new SupersedeLayoutStep(new ListLogger());
    await using var bare = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();
    await using var withOptions = new ServiceCollection().AddSingleton(_connection())
      .AddSingleton(Options.Create(new SupersedingLayoutOptions())).BuildServiceProvider();

    await step.SyncAsync(bare, CancellationToken.None);
    var stored = await _storedAsync();
    var again = await step.SyncAsync(withOptions, CancellationToken.None);

    await Assert.That(stored[TypeNameFormatter.Format(typeof(MarkerProbeValueSet))]).IsEqualTo((short)3)
      .Because("the registered superseding types are resolved, each by what its attribute declares");
    await Assert.That(stored[TypeNameFormatter.Format(typeof(SupersedingProbeEmbedded))]).IsEqualTo((short)0);
    await Assert.That(again).IsEqualTo(0);
  }

  [Test]
  public async Task TheStep_RunsInTheMaintenanceCycle_AndItsArgumentsAreCheckedAsync() {
    await using var services = _services(SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), _types, _declared));
    var step = SupersedeLayoutStep.FromServices(services);

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("supersede-layouts");
    await Assert.That((await _storedAsync()).Count).IsEqualTo(3);
    await Assert.That(() => new SupersedeLayoutStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayoutStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.RunAsync((MaintenanceRunContext)null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await step.SyncAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private ServiceProvider _services(SupersedeLayouts layouts) =>
    new ServiceCollection().AddSingleton(_connection()).AddSingleton(layouts).BuildServiceProvider();

  private async Task<Dictionary<string, short>> _storedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type, layout FROM wh_supersede_layouts";
    var stored = new Dictionary<string, short>(StringComparer.Ordinal);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      stored[reader.GetString(0)] = reader.GetInt16(1);
    }
    return stored;
  }

  private sealed class FixedCatalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }

  private sealed class ListLogger : ILogger<SupersedeLayoutStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }
}
