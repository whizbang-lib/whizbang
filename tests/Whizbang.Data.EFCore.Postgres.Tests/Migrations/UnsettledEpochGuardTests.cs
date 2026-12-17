// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3158: whether a digest epoch is still unsettled is decided by one rule: <c>wh_unsettled_from</c> gives the settle
/// instant, <c>wh_arrived_unsettled</c> says whether one arrival is at or after it, and the fold's read
/// (<c>_wh_read_epoch_buckets</c>) asks it of every row of an epoch's range, for the closure and the sealed-history
/// re-check alike. The rule was written three times. This reads every function's latest definition and fails on the
/// settle instant computed inline, or an arrival compared with the instant inline, anywhere else.
/// </summary>
/// <remarks>
/// <para>
/// The windows' settled cut predates the one rule and asks the same instant of a window rather than an epoch; each is
/// allowed by its exact text until it is brought onto the rule, and an allowance that no longer matches fails. Two sites
/// read a different clock altogether (a physical field move's settle, a digest bucket's last write) and are allowed for
/// that reason.
/// </para>
/// <para>
/// The three are held to one answer by
/// <c>UnsettledEpochAgreementTests.TheClosureTheReadAndTheRecheck_GiveOneAnswer_ForAnEpochHoldingEachKindOfRowAsync</c>.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#seal-re-check</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1441_AnEpochsSettlednessIsDecidedOnce.sql</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class UnsettledEpochGuardTests {
  /// <summary>The settle instant, once.</summary>
  private const string INSTANT = "wh_unsettled_from";

  /// <summary>Whether one arrival is unsettled, once.</summary>
  private const string ARRIVAL = "wh_arrived_unsettled";

  // The settle instant computed: a time less the settle window.
  [GeneratedRegex(@"-\s*make_interval\s*\(\s*secs\s*=>\s*[\w.]*settle\w*\s*\)|\bNOW\(\)\s*-\s*p_settle\b", RegexOptions.IgnoreCase)]
  private static partial Regex InstantComputed();

  // An arrival compared with the instant.
  [GeneratedRegex(@"\bcreated_at\s*(?:>=|<=|<|>)\s*[\w.]*unsettled_from\b", RegexOptions.IgnoreCase)]
  private static partial Regex ArrivalCompared();

  // A call of the arrival's rule.
  [GeneratedRegex(@"\bwh_arrived_unsettled\(")]
  private static partial Regex ArrivalAsked();

  private const string WINDOW_REASON = "a digest window's settled cut: the same instant, asked of a window rather than an "
    + "epoch, by a function that predates the one rule; bringing the windows onto wh_unsettled_from is a follow-up of #3158";

  /// <summary>Sites allowed by exact text: the function, the text, and why it is not a second rule.</summary>
  private static readonly (string Where, string Text, string Reason)[] _allowed = [
    ("compute_type_digests_epoch", "p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("compute_type_digests_epoch_window", "p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("integrity_settled_max", "p_now - make_interval(secs => p_settle_seconds)",
      "a lane's settled head for a windowed answer (092, 1090), which also reaches removed history: a window's question"),
    ("wh_compute_stream_digests_window", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("wh_compute_stream_digests_window_streams", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("wh_compute_stream_digests_window_archived", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("wh_compute_stream_digests_window_archived_streams", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)", WINDOW_REASON),
    ("wh_verified_placement_place_subset", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)",
      "a placement takes only settled events, so a placed event never holds an epoch open: the window it completes is its cut"),
    ("wh_verified_placement_place_window", "v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds)",
      "the same, for a placement by the window it completes"),
    ("wh_unsequenced_received_type_digests", "es.created_at >= NOW() - p_settle",
      "a type-level answer's unsequenced arrivals, on the database clock with an interval window (662): a window's question"),
    ("wh_heal_stream_digests_slice", "d.updated_at < NOW() - p_settle",
      "a digest bucket's last write, not an event's arrival: whether a bucket is quiet enough to heal"),
    ("wh_fill_physical_columns", "armed_at < now() - p_settle", "a physical field move's settle, not an event's arrival"),
    ("wh_settle_physical_moves", "armed_at < now() - p_settle", "a physical field move's settle, not an event's arrival"),
  ];

  [Test]
  public async Task NoSqlFunction_DecidesAnArrivalsSettlednessInline_OutsideTheOneRuleAsync() {
    var functions = OneImplementationScan.LatestDefinitions();
    await Assert.That(functions.Keys).Contains(INSTANT).Because("precondition: the settle instant is defined");
    await Assert.That(functions.Keys).Contains(ARRIVAL).Because("precondition: the arrival's rule is defined");
    await Assert.That(functions.Keys).Contains("wh_recheck_digest_epochs").Because("precondition: the re-check is among the functions read");

    var findings = OneImplementationScan.SqlFindings(
      functions.Where(f => f.Key is not INSTANT and not ARRIVAL), InstantComputed(), ArrivalCompared());
    var (offenders, stale) = OneImplementationScan.Judge(findings, _allowed);

    await Assert.That(offenders).IsEmpty()
      .Because($"these decide an arrival's settledness inline; ask {INSTANT} and {ARRIVAL}: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty().Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheClosureTheReadAndTheRecheck_EachReadTheOneRuleAsync() {
    var functions = OneImplementationScan.LatestDefinitions();

    await Assert.That(ArrivalAsked().Count(functions["_wh_read_epoch_buckets"])).IsEqualTo(2)
      .Because("the fold's read asks the rule of every row of the range, on either lane");
    await Assert.That(functions["wh_close_digest_epochs"]).Contains(INSTANT + "(").And.Contains(ARRIVAL + "(")
      .Because("the closure takes the instant and its settled maximum from the rule");
    await Assert.That(functions["wh_recheck_digest_epochs"]).Contains(INSTANT + "(").And.Contains("_wh_read_epoch_buckets(")
      .And.DoesNotContain("created_at")
      .Because("the re-check asks the fold's read the closure asks, and compares no arrival itself");
  }

  [Test]
  public async Task TheGuard_FlagsTheInstantAndAnArrivalComparedInline_AndPassesTheOneRuleAsync() {
    var functions = OneImplementationScan.LatestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_probe(p_now TIMESTAMPTZ, p_settle_seconds INTEGER) RETURNS BOOLEAN AS $$
          -- es.created_at >= p_now - make_interval(secs => p_settle_seconds) in a comment is not code
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                         WHERE es.created_at >= p_now - make_interval(secs => p_settle_seconds))
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compares(p_unsettled_from TIMESTAMPTZ) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.created_at > p_unsettled_from)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_interval(p_settle INTERVAL) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.created_at >= NOW() - p_settle)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_asks(p_now TIMESTAMPTZ, p_settle_seconds INTEGER) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                         WHERE __SCHEMA__.wh_arrived_unsettled(es.created_at, __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds)))
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsettled_from(p_now TIMESTAMPTZ, p_settle_seconds INTEGER) RETURNS TIMESTAMPTZ AS $$
          SELECT p_now - make_interval(secs => p_settle_seconds)
        $$ LANGUAGE sql STABLE;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_arrived_unsettled(p_created_at TIMESTAMPTZ, p_unsettled_from TIMESTAMPTZ) RETURNS BOOLEAN AS $$
          SELECT p_created_at >= p_unsettled_from
        $$ LANGUAGE sql IMMUTABLE;
        """),
    ]);

    var flagged = OneImplementationScan.SqlFindings(
        functions.Where(f => f.Key is not INSTANT and not ARRIVAL), InstantComputed(), ArrivalCompared())
      .Select(f => f.Where).Distinct().Order(StringComparer.Ordinal).ToList();

    await Assert.That(flagged).IsEquivalentTo(["wh_compares", "wh_interval", "wh_probe"])
      .Because("the instant computed, either way it is written, and an arrival compared with the instant are flagged; a "
        + "function asking the rule, the rule itself and a comment are not");
  }
}
