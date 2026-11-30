// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2518 (round 9): each feature that waits for the whole fleet gates on a heartbeat marker of its own. #2625 and #2518 both
/// raised <c>stored_form_level</c> from 1 to 2, git merged the identical edits without a conflict, and a mixed fleet could
/// have opened the strong-id gate for instances that cannot read the new form. A marker one feature owns cannot collide
/// that way, and a release that carries one feature never claims another. <c>stored_form_level</c> is frozen at 2, the two
/// features that already gate on it.
/// </summary>
/// <remarks>
/// <see cref="_owners"/> names the feature behind every marker level a migration gates on. A new gate fails
/// <see cref="EveryGate_IsDeclared_WithTheFeatureThatOwnsItAsync"/> until it is declared here, and a declaration that
/// shares a marker with another feature fails <see cref="NoTwoFeatures_GateOnTheSameMarkerAsync"/>.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Messaging/HeartbeatRequest.cs</code-under-test>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
[Category("Unit")]
public partial class HeartbeatMarkerGateGuardTests {
  private sealed record Gate(string Marker, int Level, string Feature);

  /// <summary>Every marker level a migration gates on, and the one feature it belongs to.</summary>
  private static readonly Gate[] _owners = [
    new(HeartbeatRequest.STORED_FORM_LEVEL_KEY, 1, "#2323 stored metadata trim"),
    new(HeartbeatRequest.STORED_FORM_LEVEL_KEY, 2, "#2625 packed vectors"),
    new(HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY, 1, "#2555 partition ownership by map"),
    new(HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, 1, "#2518 strong ids stored as UUID strings"),
  ];

  /// <summary>The marker shared before this rule; the features already on it stay, and no other joins them.</summary>
  private static readonly string[] _frozenSharedMarkerFeatures = ["#2323 stored metadata trim", "#2625 packed vectors"];

  [GeneratedRegex(@"metadata\s*->>\s*'([a-z_]+)'\s*\)\s*::\s*NUMERIC\s*>=\s*(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex _numericGate();

  private static string _migrationsDirectory() => Path.GetFullPath(Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Whizbang.Data.Postgres", "Migrations"));

  private static async Task<List<(string File, string Marker, int Level)>> _gatesAsync() {
    var gates = new List<(string, string, int)>();
    foreach (var path in Directory.GetFiles(_migrationsDirectory(), "*.sql").Order(StringComparer.Ordinal)) {
      foreach (Match m in _numericGate().Matches(await File.ReadAllTextAsync(path))) {
        gates.Add((Path.GetFileName(path), m.Groups[1].Value,
          int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)));
      }
    }
    return gates;
  }

  [Test]
  public async Task TheGuard_ReadsTheRealGatesAsync() {
    var gates = await _gatesAsync();

    await Assert.That(gates.Select(g => g.File)).Contains("537_StoredMetadataLeavesOutWhatTheRowHolds.sql")
      .Because("a guard over no gates proves nothing");
    await Assert.That(gates.Select(g => g.File)).Contains("562_StrongIdsStoredAsUuidStrings.sql");
  }

  [Test]
  public async Task EveryGate_IsDeclared_WithTheFeatureThatOwnsItAsync() {
    var gates = await _gatesAsync();

    var undeclared = gates.Where(g => !_owners.Any(o => o.Marker == g.Marker && o.Level == g.Level))
      .Select(g => $"{g.File}: {g.Marker} >= {g.Level}").Distinct().ToList();
    var unused = _owners.Where(o => !gates.Any(g => g.Marker == o.Marker && g.Level == o.Level))
      .Select(o => $"{o.Marker} {o.Level} ({o.Feature})").ToList();

    await Assert.That(undeclared).IsEmpty()
      .Because("a new gate declares the one feature it belongs to, beside its own marker");
    await Assert.That(unused).IsEmpty().Because("a declaration names a gate some migration holds");
  }

  [Test]
  public async Task NoTwoFeatures_GateOnTheSameMarkerAsync() {
    var shared = _owners.GroupBy(o => o.Marker)
      .Where(g => g.Select(o => o.Feature).Distinct().Count() > 1
                  && (g.Key != HeartbeatRequest.STORED_FORM_LEVEL_KEY
                      || !g.Select(o => o.Feature).Order(StringComparer.Ordinal).SequenceEqual(_frozenSharedMarkerFeatures)))
      .Select(g => $"{g.Key}: {string.Join(", ", g.Select(o => o.Feature).Distinct())}").ToList();
    var twoAtOneLevel = _owners.GroupBy(o => (o.Marker, o.Level)).Where(g => g.Count() > 1)
      .Select(g => $"{g.Key.Marker} {g.Key.Level}").ToList();

    await Assert.That(shared).IsEmpty()
      .Because("a feature that waits for the fleet announces itself under a marker of its own; stored_form_level is "
        + "frozen with the two features already on it");
    await Assert.That(twoAtOneLevel).IsEmpty().Because("two features at one level of one marker collide silently in a merge");
  }

  [Test]
  public async Task TheHeartbeat_AnnouncesEachMarker_AtTheHighestLevelGatedOnItAsync() {
    using var heartbeat = JsonDocument.Parse(new HeartbeatRequest(Guid.Empty, "svc", "host", 1).MetadataJson());

    var wrong = _owners.GroupBy(o => o.Marker)
      .Select(g => (Marker: g.Key, Highest: g.Max(o => o.Level),
        Announced: heartbeat.RootElement.TryGetProperty(g.Key, out var v) ? v.GetInt32() : (int?)null))
      .Where(m => m.Announced != m.Highest)
      .Select(m => $"{m.Marker}: gated up to {m.Highest}, announced {m.Announced?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "never"}")
      .ToList();

    await Assert.That(wrong).IsEmpty()
      .Because("a gate whose level no build announces never opens, and a level no gate asks for announces nothing");
  }
}
