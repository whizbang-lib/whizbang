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
    ["_wh_integrity_exclusion_restate_lost"] =
      "refolds only received lanes: it re-states exclusion marks, which never hold this service's own events (#3292)",
    ["_wh_flag_at_most_once_occurrences"] = "a one-time upgrade pass: only migration 214 calls it, while applying, with 214's own definition",
    ["wh_recount_mixed_lane_keys"] = "a one-time upgrade pass: only migration 988 calls it, while applying, with 988's own definition",
  };

  /// <summary>
  /// The functions that refold sealed epochs themselves or write stored events, and record no rewrite, with why none of
  /// them changes what this service's own lane answers above its sealed end.
  /// </summary>
  private static readonly Dictionary<string, string> _changeNothingAboveTheSealedEnd = new(StringComparer.Ordinal) {
    // The folds: the events did not change; the stored fold is recomputed from them, and a window above the sealed end is
    // answered from the events.
    ["_wh_refold_epoch_if_drifted"] = "a fold heal: it refolds a sealed epoch whose stored fold drifted from its events",
    // 1337 (#3087): close_digest_epochs' body, which no longer heals; close_digest_epochs is a wrapper that writes nothing.
    ["wh_close_digest_epochs"] = "seals new epochs, changing no stored event",
    ["wh_recheck_digest_epochs"] = "a fold heal: it re-checks sealed epochs against their events",
    // Other origins' lanes only.
    ["_wh_integrity_move_origins"] = "moves events between received lanes: its callers move only events held under another origin, to an owner that is not this service",
    ["_wh_place_carried_events"] = "places received events a cut carried without a position (only received events are carried unplaced)",
    ["_wh_uncarry_restored"] = "its own refold is of received lanes: only received events are carried unplaced, and so placed",
    ["_wh_uncarry_restored_by_bucket"] = "its own refold is of received lanes: only received events are carried unplaced, and so placed",
    ["wh_apply_origin_places"] = "moves a received copy's place to the one its origin answered",
    ["wh_resolve_double_counted_slot"] = "called with the origin a received bucket is compared against",
    ["wh_integrity_exclude"] = "changes received lanes only: an exclusion refuses this service's own events",
    ["wh_integrity_unexclude"] = "changes received lanes only: it reverses exclusions",
    // Cuts carry their digest, so what a window answers stays.
    ["wh_archive_stream"] = "a cut: it carries the digest of what it removes",
    ["wh_truncate_stream_prefix"] = "a cut: it carries the digest of what it removes",
    ["wh_purge_streams"] = "a cut: it carries the digest of what it removes",
    ["wh_reap_superseded_events"] = "removes superseded copies, which no fold counts, and hands each key's place on unchanged",
    ["_wh_hand_on_slots"] = "hands a key's place and slot type on to the next copy, so the key counts where it did",
    // Fields no fold reads.
    ["stamp_pending_commit_sequences"] = "an append: it gives an event its first position, past every position a consumer verified",
    ["wh_backfill_event_bodies"] = "moves bodies to their own table; no field a fold reads",
    ["wh_backfill_event_bodies_batch"] = "moves bodies to their own table; no field a fold reads",
    ["wh_complete_outbox_published_as_sent"] = "marks how an event was published; no field a fold reads",
    ["wh_complete_outbox_published_with_outcomes"] = "marks how an event was published, as wh_complete_outbox_published_as_sent does (#3406); no field a fold reads",
    ["wh_normalize_aggregate_type_batch"] = "normalizes the aggregate type, which no fold reads",
    ["wh_refile_events"] = "moves events between streams at their positions, types and tenants, which is what a window compares",
    ["wh_resequence_stream_by_rule"] = "renumbers stream versions by the stream order rule in force (#2994), which no fold reads",
    ["wh_fill_origin_stream_versions"] = "records a received event's origin stream version (#2994), which no fold reads",
    ["prune_ancient_ephemeral_pointers"] = "removes ephemeral events, which no fold counts",
    // One-time passes, run by their own migration or worklist with the definition that held then.
    ["_wh_flag_at_most_once_occurrences"] = "a one-time upgrade pass: only migration 214 calls it, while applying",
    ["wh_recount_mixed_lane_keys"] = "a one-time upgrade pass: only migration 988 calls it, while applying",
    ["wh_recompute_superseding_digests"] = "a one-time upgrade pass: only migration 461 calls it, while applying",
    ["wh_remove_rewind_lifecycle_events_batch"] = "a one-time cleanup of the worklist migration 210 built, recorded done once drained",
  };

  [GeneratedRegex(@"__SCHEMA__\.(refold_digest_epochs|_wh_fold_digest_epoch)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex RefoldCall();

  [GeneratedRegex(@"(UPDATE|DELETE\s+FROM)\s+__SCHEMA__\.wh_event_store\b", RegexOptions.IgnoreCase)]
  private static partial Regex EventRowWrite();

  // A record of what changed: the local rows' positions and types, or the typed range refold.
  [GeneratedRegex(@"__SCHEMA__\.(_wh_note_local_rows_rewritten|_wh_refold_epochs_covering_types)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex RecordsTheChange();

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

  /// <summary>
  /// #3046: a change of this service's own lane above its sealed end is answered from the events, and no epoch's refold
  /// records it, so a writer that moves events into or out of the lane, or changes how they count, records the positions
  /// and types it changed (<c>_wh_note_local_rows_rewritten</c>), or a consumer sealed above them keeps a seal over history
  /// that changed. A function that refolds sealed epochs itself or writes stored events, and records nothing, must be
  /// listed with why it changes nothing a window above the sealed end answers.
  /// </summary>
  [Test]
  public async Task EveryWriterOfThisServicesLane_RecordsWhatItChangedAboveTheSealedEndAsync() {
    var latest = _latestFunctionBodies(_migrationsDirectory());
    await Assert.That(latest.Keys.Count).IsGreaterThan(100)
      .Because("precondition: the scan found the migrations' functions, or it would pass by reading nothing");

    var silent = latest
      .Where(f => f.Key is not ("refold_digest_epochs" or "_wh_fold_digest_epoch" or "_wh_refold_epochs_covering_types"))
      .Select(f => (f.Key, Code: LineComment().Replace(f.Value, string.Empty)))
      .Where(f => (RefoldCall().IsMatch(f.Code) || EventRowWrite().IsMatch(f.Code)) && !RecordsTheChange().IsMatch(f.Code))
      .Select(f => f.Key)
      .Order(StringComparer.Ordinal)
      .ToList();
    await Assert.That(silent.Count).IsGreaterThan(10)
      .Because("precondition: the scan finds the writers, or it would pass by reading nothing");

    var unlisted = silent.Where(c => !_changeNothingAboveTheSealedEnd.ContainsKey(c)).ToList();
    await Assert.That(unlisted).IsEmpty()
      .Because("these functions change stored events or sealed epochs and record no rewrite, so a consumer sealed above "
        + "this service's sealed end keeps a seal over history they changed; call _wh_note_local_rows_rewritten with the "
        + "events (before they leave this service's lane, after they join it), or list the function here with why it "
        + "changes nothing a window above the sealed end answers: " + string.Join(", ", unlisted));
    var stale = _changeNothingAboveTheSealedEnd.Keys.Where(k => !silent.Contains(k)).Order(StringComparer.Ordinal).ToList();
    await Assert.That(stale).IsEmpty()
      .Because("these are listed but now record what they change, or no longer exist; remove them: " + string.Join(", ", stale));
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
