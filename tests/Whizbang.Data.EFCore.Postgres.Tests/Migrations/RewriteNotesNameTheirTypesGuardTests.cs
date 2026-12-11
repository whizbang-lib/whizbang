// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3046: a rewrite of this service's own lane is recorded for the types it changed, so a rewrite of one type never lowers
/// the seal of a consumer of another. The range refold that names no types (<c>_wh_refold_epochs_covering</c>) and the
/// floor note (<c>_wh_note_origin_rewrite</c>) record the part of a rewrite above the lane's sealed end as a range of
/// unknown types, which every consumer counts. A function whose latest definition calls either must be listed here with
/// why it never rewrites this service's lane that way; any other must call <c>_wh_refold_epochs_covering_types</c> with
/// the types it changed, as reclassification, the retired-type purge and the archive restore do.
/// </summary>
/// <remarks>The scan reads each function's latest definition across the migrations, honoring later
/// <c>drop_all_overloads</c> calls, as <see cref="DigestEligibilityGuardTests"/> does.</remarks>
/// <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
[Category("Shard3")]
public partial class RewriteNotesNameTheirTypesGuardTests {
  /// <summary>The callers that may name no types, and why.</summary>
  private static readonly Dictionary<string, string> _mayNameNoTypes = new(StringComparer.Ordinal) {
    ["wh_adopt_redelivered_origin"] = "refolds only the redelivering origin's lane, which is never this service's own",
    ["wh_reconcile_redelivered_bundle_by_first_hop"] = "refolds only the redelivering origin's lane, which is never this service's own",
    ["wh_reconcile_redelivered_bundle_counting_satisfied"] = "refolds only the redelivering origin's lane, which is never this service's own",
    ["wh_integrity_exclude"] = "refolds only received lanes: an exclusion refuses this service's own events",
    ["wh_integrity_unexclude"] = "refolds only received lanes: it reverses exclusions, which never hold this service's own events",
    ["_wh_flag_at_most_once_occurrences"] = "a one-time upgrade pass: only migration 214 calls it, while applying, with 214's own definition",
    ["wh_recount_mixed_lane_keys"] = "a one-time upgrade pass: only migration 988 calls it, while applying, with 988's own definition",
  };

  [GeneratedRegex(@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+__SCHEMA__\.(?<name>[a-z_0-9]+)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex CreateFunction();

  [GeneratedRegex(@"drop_all_overloads\s*\(\s*'(?<name>[a-z_0-9]+)'\s*\)", RegexOptions.IgnoreCase)]
  private static partial Regex DropAllOverloads();

  [GeneratedRegex(@"\$(?<tag>[a-z_]*)\$", RegexOptions.IgnoreCase)]
  private static partial Regex DollarQuote();

  // A call of the range refold or the floor note that names no types (not their _types or _range forms).
  [GeneratedRegex(@"__SCHEMA__\.(_wh_refold_epochs_covering|_wh_note_origin_rewrite)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex UntypedCall();

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex LineComment();

  [Test]
  public async Task EveryRewriteOfThisServicesLane_NamesTheTypesItChangedAsync() {
    var latest = _latestFunctionBodies(_migrationsDirectory());
    await Assert.That(latest.Keys.Count).IsGreaterThan(100)
      .Because("precondition: the scan found the migrations' functions, or it would pass by reading nothing");
    await Assert.That(latest.ContainsKey("_wh_refold_epochs_covering_types")).IsTrue()
      .Because("precondition: the typed range refold is among the functions read");

    var callers = latest
      .Where(f => f.Key is not ("_wh_refold_epochs_covering" or "_wh_note_origin_rewrite")
        && UntypedCall().IsMatch(LineComment().Replace(f.Value, string.Empty)))
      .Select(f => f.Key)
      .Order(StringComparer.Ordinal)
      .ToList();

    var unlisted = callers.Where(c => !_mayNameNoTypes.ContainsKey(c)).ToList();
    await Assert.That(unlisted).IsEmpty()
      .Because("these functions record the part of their rewrite above the sealed end for unknown types, so every consumer "
        + "of this service lowers its seal for history of types they did not change; call _wh_refold_epochs_covering_types "
        + "with the types changed (_wh_rewritten_types_of), or list the function here with why it never rewrites this "
        + "service's lane: " + string.Join(", ", unlisted));
    var stale = _mayNameNoTypes.Keys.Where(k => !callers.Contains(k)).Order(StringComparer.Ordinal).ToList();
    await Assert.That(stale).IsEmpty()
      .Because("these are listed but no longer call the untyped refold or note; remove them so the list stays the exceptions: "
        + string.Join(", ", stale));
  }

  private static Dictionary<string, string> _latestFunctionBodies(string directory) {
    var latest = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(directory, "*.sql").Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
               .Order(MigrationFileOrder.Instance)) {
      var text = File.ReadAllText(file);
      var events = new List<(int At, string Name, string? Body)>();
      foreach (Match create in CreateFunction().Matches(text)) {
        events.Add((create.Index, create.Groups["name"].Value, _body(text, create.Index)));
      }
      foreach (Match drop in DropAllOverloads().Matches(text)) {
        events.Add((drop.Index, drop.Groups["name"].Value, null));
      }
      foreach (var (_, name, body) in events.OrderBy(e => e.At)) {
        if (body is null) {
          latest.Remove(name);
        } else {
          latest[name] = body;
        }
      }
    }
    return latest;
  }

  private static string _body(string text, int from) {
    var open = DollarQuote().Match(text, from);
    if (!open.Success) {
      return string.Empty;
    }
    var close = text.IndexOf(open.Value, open.Index + open.Length, StringComparison.Ordinal);
    return close < 0 ? text[(open.Index + open.Length)..] : text[(open.Index + open.Length)..close];
  }

  private static string _migrationsDirectory() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src")) && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return Path.Combine(
      dir?.FullName ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards"),
      "src", "Whizbang.Data.Postgres", "Migrations");
  }
}
