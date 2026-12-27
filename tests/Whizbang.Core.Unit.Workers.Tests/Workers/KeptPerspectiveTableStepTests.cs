// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3358: the maintenance step that gives a table a blue-green rebuild kept a time limit. It asks the driver's swapper with
/// the configured retention and lock timeout, and reports each table once at the level an operator needs.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
public class KeptPerspectiveTableStepTests {
  private const string RETENTION_KEY = "Whizbang:Workers:Maintenance:KeptPerspectiveTableRetention";
  private const string LOCK_TIMEOUT_KEY = "Whizbang:Workers:Maintenance:KeptPerspectiveTableDropLockTimeout";
  private static readonly DateTimeOffset _since = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task EachCycle_AsksTheSwapper_WithTheConfiguredRetentionAndLockTimeoutAsync() {
    var swapper = new Swapper([]);
    var options = new MaintenanceWorkerOptions {
      KeptPerspectiveTableRetention = TimeSpan.FromDays(3),
      KeptPerspectiveTableDropLockTimeout = TimeSpan.FromMilliseconds(250),
    };

    var log = await _runAsync(swapper, options);

    await Assert.That(swapper.Asked).IsEquivalentTo([(TimeSpan.FromDays(3), TimeSpan.FromMilliseconds(250))]);
    await Assert.That(log).IsEmpty();
  }

  [Test]
  [Arguments(KeptPerspectiveTableOutcome.Dropped, false, LogLevel.Information, "Dropped wh_per_a_bg_old")]
  [Arguments(KeptPerspectiveTableOutcome.LockTimedOut, false, LogLevel.Information, "did not get its lock within 00:00:02")]
  [Arguments(KeptPerspectiveTableOutcome.DropFailed, false, LogLevel.Warning, "refused to drop it: the reason")]
  [Arguments(KeptPerspectiveTableOutcome.NotProven, true, LogLevel.Warning, "but the reason, so it is never dropped")]
  [Arguments(KeptPerspectiveTableOutcome.NotProven, false, LogLevel.Debug, "is kept")]
  [Arguments(KeptPerspectiveTableOutcome.Kept, true, LogLevel.Information, "Found wh_per_a_bg_old")]
  [Arguments(KeptPerspectiveTableOutcome.Kept, false, LogLevel.Debug, "is kept")]
  [Arguments((KeptPerspectiveTableOutcome)99, true, LogLevel.Debug, "is kept")]
  public async Task EachTable_IsReportedAtTheLevelItNeeds_AndOneNotProvenOnlyTheFirstTimeAsync(
      KeptPerspectiveTableOutcome outcome, bool firstSeen, LogLevel level, string says) {
    var table = new KeptPerspectiveTable("wh_per_a_bg_old", 8192, _since, _since.AddDays(14), outcome, firstSeen, "the reason");

    var log = await _runAsync(new Swapper([table]), new MaintenanceWorkerOptions());

    await Assert.That(log.Select(l => l.Level)).IsEquivalentTo([level]);
    await Assert.That(log[0].Message).Contains(says);
    await Assert.That(log[0].Message).Contains("wh_per_a_bg_old");
  }

  [Test]
  public async Task WithNoSwapper_ThereIsNothingToDoAsync() {
    await Assert.That(await _runAsync(null, new MaintenanceWorkerOptions())).IsEmpty();
  }

  [Test]
  public async Task TheSettings_HaveDefaults_AndAreValidatedNamingTheirKeysAsync() {
    var validator = new MaintenanceWorkerOptionsValidator();
    var defaults = new MaintenanceWorkerOptions();

    await Assert.That(defaults.KeptPerspectiveTableRetention).IsEqualTo(TimeSpan.FromDays(14));
    await Assert.That(defaults.KeptPerspectiveTableDropLockTimeout).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(validator.Validate(null, defaults).Succeeded).IsTrue();
    foreach (var retention in new[] { TimeSpan.Zero, TimeSpan.FromDays(-1) }) {
      await Assert.That(validator.Validate(null, new MaintenanceWorkerOptions { KeptPerspectiveTableRetention = retention }).FailureMessage).Contains(RETENTION_KEY);
    }
    foreach (var timeout in new[] { TimeSpan.Zero, TimeSpan.FromDays(30) }) {
      await Assert.That(validator.Validate(null, new MaintenanceWorkerOptions { KeptPerspectiveTableDropLockTimeout = timeout }).FailureMessage).Contains(LOCK_TIMEOUT_KEY);
    }
  }

  [Test]
  public async Task TheWorkers_RegisterTheStepOnce_AndBindItsSettingsAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [RETENTION_KEY] = "30.00:00:00",
      [LOCK_TIMEOUT_KEY] = "00:00:05",
    }).Build());
    services.AddWhizbangWorkers();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<MaintenanceWorkerOptions>>().Value;

    await Assert.That(provider.GetServices<IMaintenanceStep>().OfType<KeptPerspectiveTableStep>().Single().Name).IsEqualTo("kept-perspective-tables");
    await Assert.That(options.KeptPerspectiveTableRetention).IsEqualTo(TimeSpan.FromDays(30));
    await Assert.That(options.KeptPerspectiveTableDropLockTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ItsArguments_AreCheckedAsync() {
    await Assert.That(() => new KeptPerspectiveTableStep(null!, NullLogger<KeptPerspectiveTableStep>.Instance)).Throws<ArgumentNullException>();
    await Assert.That(() => new KeptPerspectiveTableStep(Options.Create(new MaintenanceWorkerOptions()), null!)).Throws<ArgumentNullException>();
    var step = new KeptPerspectiveTableStep(Options.Create(new MaintenanceWorkerOptions()), NullLogger<KeptPerspectiveTableStep>.Instance);
    await Assert.That(async () => await step.RunAsync(null!)).Throws<ArgumentNullException>();
  }

  private static async Task<List<(LogLevel Level, string Message)>> _runAsync(Swapper? swapper, MaintenanceWorkerOptions options) {
    var services = new ServiceCollection();
    if (swapper is not null) {
      services.AddSingleton<IPerspectiveTableSwapper>(swapper);
    }
    await using var provider = services.BuildServiceProvider();
    var logger = new ListLogger();
    await new KeptPerspectiveTableStep(Options.Create(options), logger).RunAsync(provider, CancellationToken.None);
    return logger.Entries;
  }

  private sealed class ListLogger : ILogger<KeptPerspectiveTableStep> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed class Swapper(IReadOnlyList<KeptPerspectiveTable> tables) : IPerspectiveTableSwapper {
    public List<(TimeSpan Retention, TimeSpan LockTimeout)> Asked { get; } = [];

    public Task<IReadOnlyList<KeptPerspectiveTable>> DropExpiredPreviousTablesAsync(TimeSpan retention, TimeSpan lockTimeout, CancellationToken cancellationToken) {
      Asked.Add((retention, lockTimeout));
      return Task.FromResult(tables);
    }

    public Task<string?> FindTableAsync(string modelTypeName, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<string> CreateShadowAsync(string liveTable, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task DeleteRowsAsync(string table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<string?> SwapAsync(PerspectiveTableSwap swap, Func<CancellationToken, Task> underWriteLock, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task DropAsync(string table, CancellationToken cancellationToken) => throw new NotSupportedException();
  }
}
