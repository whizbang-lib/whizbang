// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2910 gravity: a role-gated worker (a background service that asks <c>MaintainerDuty.IsThisInstancesTurn</c>) opens
/// every scope it works in through <c>MaintenanceLaneScope.CreateAsync</c>, so on the maintainer-role holder its database
/// work runs on the maintenance lane and never on the pooled connections the hot path uses. A plain
/// <c>CreateScope</c> or <c>CreateAsyncScope</c> in one fails this test.
/// </summary>
/// <remarks>
/// The workers are found by machine (every <c>BackgroundService</c> under <c>src</c> that asks the duty), then checked
/// against the eight the lane was built for, so a worker added or renamed without the lane fails one of the two tests.
/// The database side of the same rule, that the lane's scope runs every step and coordinator call on a lane slot, is
/// <c>MaintenanceLaneIntegrationTests</c> in the Postgres driver's tests.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
[Category("Workers")]
public partial class RoleGatedWorkerLaneGuardTests {
  private static readonly string[] _expected = [
    "src/Whizbang.Core/Workers/IntegrityAuditWorker.cs",
    "src/Whizbang.Core/Workers/IntegrityCheckpointWorker.cs",
    "src/Whizbang.Core/Workers/IntegrityDeliveryWorker.cs",
    "src/Whizbang.Core/Workers/IntegrityLedgerRecheckWorker.cs",
    "src/Whizbang.Core/Workers/MaintenanceWorker.cs",
    "src/Whizbang.Core/Workers/OriginReattributionWorker.cs",
    "src/Whizbang.Core/Workers/RepairDrainWorker.cs",
    "src/Whizbang.Core/Workers/SubscriptionBackfillWorker.cs",
  ];

  // The plain scopes a worker may open, each with its reason: none of them reaches the database.
  private static readonly Dictionary<string, (int Count, string Reason)> _allowedPlainScopes = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/Workers/RepairDrainWorker.cs"] = (1, "resolves the probe-cadence meter once at start"),
    ["src/Whizbang.Core/Workers/SubscriptionBackfillWorker.cs"] = (1, "resolves the probe-cadence meter once at start"),
  };

  [Test]
  public async Task TheRoleGatedWorkers_AreTheEightTheLaneServesAsync() {
    var found = _roleGatedWorkers().Keys.Order(StringComparer.Ordinal).ToList();

    await Assert.That(found).IsEquivalentTo(_expected)
      .Because($"a role-gated worker was added or removed; route it through MaintenanceLaneScope and update this list: {string.Join(", ", found)}");
  }

  [Test]
  public async Task EveryRoleGatedWorker_OpensItsScopesOnTheMaintenanceLaneAsync() {
    var workers = _roleGatedWorkers();
    var plain = workers
      .Where(w => _plainScope().Count(w.Value) > (_allowedPlainScopes.TryGetValue(w.Key, out var allowed) ? allowed.Count : 0))
      .Select(w => w.Key).ToList();
    var stale = _allowedPlainScopes.Where(a => !workers.TryGetValue(a.Key, out var text) || _plainScope().Count(text) != a.Value.Count)
      .Select(a => a.Key).ToList();
    var unrouted = workers.Where(w => !w.Value.Contains("MaintenanceLaneScope.CreateAsync(", StringComparison.Ordinal)).Select(w => w.Key).ToList();

    await Assert.That(plain).IsEmpty()
      .Because($"open the scope with MaintenanceLaneScope.CreateAsync, not a plain scope: {string.Join(", ", plain)}");
    await Assert.That(stale).IsEmpty()
      .Because($"an allowed plain scope is gone; shrink the allowlist: {string.Join(", ", stale)}");
    await Assert.That(unrouted).IsEmpty()
      .Because($"a role-gated worker runs its cycle on the maintenance lane: {string.Join(", ", unrouted)}");
  }

  /// <summary>
  /// A maintenance step reaches the database through the scope's context or through
  /// <c>PostgresArchiveConnection.For(services)</c>, which opens on the maintenance lane when the scope is on it; the
  /// registered archive connection opens on the pooled data source.
  /// </summary>
  [Test]
  public async Task NoMaintenanceStep_OpensTheRegisteredArchiveConnectionAsync() {
    var root = _findRepoRoot();
    var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: _csComment().Replace(File.ReadAllText(f), string.Empty)))
      .Where(f => f.Text.Contains("IMaintenanceStep {", StringComparison.Ordinal)
               && f.Text.Contains("GetRequiredService<PostgresArchiveConnection>()", StringComparison.Ordinal))
      .Select(f => f.Path)
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because($"open through PostgresArchiveConnection.For(services), so the step stays on the maintenance lane: {string.Join(", ", offenders)}");
  }

  [GeneratedRegex(@"\.Create(Async)?Scope\(")]
  private static partial Regex _plainScope();

  [GeneratedRegex(@"^\s*(?://|\*|/\*).*$|(?<=;|\{|\)|,)\s*//.*$", RegexOptions.Multiline)]
  private static partial Regex _csComment();

  private static Dictionary<string, string> _roleGatedWorkers() {
    var root = _findRepoRoot();
    return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Text: _csComment().Replace(File.ReadAllText(f), string.Empty)))
      .Where(f => f.Text.Contains(": BackgroundService", StringComparison.Ordinal)
               && f.Text.Contains("MaintainerDuty.IsThisInstancesTurn(", StringComparison.Ordinal))
      .ToDictionary(f => f.Path, f => f.Text, StringComparer.Ordinal);
  }

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
      dir = Path.GetDirectoryName(dir);
    }

    return dir ?? throw new InvalidOperationException("repository root not found");
  }
}
