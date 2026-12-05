# Integrity rule-version negotiation (#2615): design note

Status: DECIDED (owner, 2026-12-04): every recommendation accepted, N1 (a), N2 (a), N3 (b), N4 (a), N5 as stated,
N6 (a), N7 (a). Implementation in progress on feat/integrity-rule-negotiation-2615 (migration 906).
Decision already made (owner, 2026-11-30): option 3, negotiate per pair. The request carries the rule version, and both
sides compare under the highest version they share. Standing rule: integrity rule versions stay backward compatible
forever; dropping one needs the owner's explicit per-version approval; tests lock each supported older version.
Builds on: #2343 (rules library, version track), #2362 (fingerprint, pair guard), #2377 (halts survive a restart), #2329
(retired types, semantics 3), #2588 (exclusions, eligibility SQL 2, the "paused" state).

## 1. What "rule version" spans today

| Part | Where | Today | What it changes |
| --- | --- | --- | --- |
| Rule-semantics version | `RuleSemantics.VERSION` | 3 | What a digest means. Also selects the per-type canonical form (see below). |
| Eligibility SQL version | `RuleSemantics.ELIGIBILITY_SQL_VERSION` | 2 | Which rows the shared SQL rule counts (`__DIGEST_ELIGIBLE[_V2]__`, `__INTEGRITY_COUNTED[_V2]__`). |
| Per-type rule hash | `TypeRules.Hash()` over `Canonical()` | v3 form | The declared rules of one shared type. |
| Fingerprint | `RuleSet.Fingerprint()` | over both versions and the type hashes | Logs, reports, `rule_fingerprint_info`, the #2365 "rule change" note. |
| Rules library track | `rules-version.txt`, `rule-semantics.golden.txt` | 4.0.0 | Packaging; one golden line per released meaning. |

The guard today (`RuleSet.CompareWith`) halts a pair on any difference of either version, then on any shared type whose
hash differs. A missing fingerprint (a release before #2362) halts too.

**Versions that exist in the wild**, from the tags and develop merges:

| Version (semantics, SQL) | Where it shipped | Type-hash form |
| --- | --- | --- |
| none (no fingerprint) | v0.2626.0 and earlier | n/a |
| (2, 1) | stable v0.4457.0 and v0.4521.0, and alphas from 2026-11-17 | v2 form: no `retired=` field |
| (3, 1) | alphas from the #2329 merge (2026-11-20) | v3 form: `;retired=` appended |
| (3, 2) | alphas from the #2588 merge (2026-11-27), develop today | v3 form |

Semantics 1 with a fingerprint never shipped on its own: it was replaced by 2 inside the same bundle (#2362 to #2364).

### What each step actually changed (the finding that makes this cheap)

- **Semantics 1 to 2** (cuts carry their digest, a superseding key counts once): changes what every digest means,
  history-wide. Only pre-fingerprint releases are on the far side of it.
- **Semantics 2 to 3** (#2329, retired types): the digest fold did not change. A retired type is counted by no digest,
  and its rule hash says so. For every type that is not retired, a v2 answer and a v3 answer are the same bytes. What
  changed for every type is the hash's *text form* (the canonical line gained `retired=`), which is why every type hash
  differs between a v2 and a v3 service even when nothing about the type differs.
- **Eligibility SQL 1 to 2** (#2588, exclusions): the rule drops rows flagged `IntegrityExcluded` (256). A mark is
  refused for this service's own events (D1 of #2588), and the receiver compensates the origin's side itself. An origin
  only ever answers for its own lane, which never carries the flag, so an origin's answers, checkpoint counts and
  redeliveries are the same under SQL 1 and SQL 2. The step changes only what a receiver drops from both sides of its
  own comparison.

So between every pair of versions that a fingerprint-carrying release can run, **no stored digest, sealed epoch, held
fold or checkpoint count has to be recomputed**. Negotiating down today costs nothing in data; it costs only (a)
agreeing on a version, and (b) computing type hashes in the older text form. Section 3 turns that from a lucky fact into
an enforced rule for every future version.

## 2. Advertising and agreeing on a version

### Per axis, as ranges

Each axis negotiates on its own: semantics = the highest version in both semantics ranges, SQL likewise. Each step on
one axis is independent of the other (section 3 classes), so any pair in the two ranges is producible. Ranges, not
lists: versions are only ever dropped from the bottom (the floor rises, with owner approval), so a supported set stays
contiguous. A guard test holds that.

This service supports: semantics **2..3**, eligibility SQL **1..2** (decision N1).

### Wire: additive fields on `RuleFingerprint`

```csharp
public sealed record RuleFingerprint {
  // Unchanged meaning, so an old peer reads them as before: the version this message is stamped (computed) under,
  // its fingerprint, and the type hashes in that version's form.
  public required int SemanticsVersion { get; init; }
  public required int EligibilitySqlVersion { get; init; }
  public required string Fingerprint { get; init; }
  public List<TypeRuleHash> Types { get; init; } = [];

  // New, optional. Absent from an old peer: its range is exactly its one stamped version.
  public int? MinSemanticsVersion { get; init; }
  public int? MaxSemanticsVersion { get; init; }
  public int? MinEligibilitySqlVersion { get; init; }
  public int? MaxEligibilitySqlVersion { get; init; }

  // New, optional: the same types' hashes in every other supported semantics form, in Types order (no repeated names).
  public List<RuleHashForm> Forms { get; init; } = [];
}

public sealed record RuleHashForm {
  public required int SemanticsVersion { get; init; }
  public required List<string> Hashes { get; init; }
}
```

- Old peers deserialize with source-generated System.Text.Json and no `UnmappedMemberHandling` anywhere in the source,
  so unknown members are ignored. A test proves it with the real v0.4521.0 wire shape (section 7).
- `Forms` today holds at most one extra list (the v2 form beside the v3 form); the SQL axis has no form. Messages name
  one type in most paths; the audit ask and checkpoint name a window's types. Cost: 16 hex digits per type per extra form.
- A type with **no** representation in a form (a type this side retired, in the v2 form) is stamped with a
  deterministic sentinel (`RuleHashing.Short("type=X;retired")`) that no declared type can hash to. A v2 peer that still
  declares the type then sees a differing hash and reports the type, exactly as one-sided retirement does today (owner
  decision 2026-11-20). Two sides that both retired it stamp the same sentinel and agree.

### Who decides, per message kind

| Message | Direction | Stamp (primary fields) | Receiver |
| --- | --- | --- | --- |
| `RequestIntegrityManifest`, `RequestRedeliveryCommand`, drill-downs, rechecks | consumer to origin, directed | the version last negotiated with this peer; this side's max before any | negotiates from both ranges, admits, and answers under the result |
| `IntegrityManifest` (answers, halted answers) | origin to consumer, directed | the negotiated version | admits under it |
| `IntegrityCheckpoint` | origin to all consumers, broadcast | see decision N3 | negotiates from the ranges and `Forms`; an old consumer reads the primary only |

The answerer always stamps the version it negotiated, so the requester learns it from the first answer.

### An old peer is still understood, and still understands us

- **Old peer sends to us:** no range fields, so its range is its stamped version. We negotiate; if we support it we
  answer under it, with its form's hashes, and the old peer agrees. (Today: halt.)
- **We send to an old peer:** the old peer compares the primary fields only. A directed message is stamped with the
  last version negotiated with that peer, so it matches. Before anything was learned (a fresh process), the first ask is
  stamped at our max; an old peer then stops the pair and replies with a halted answer carrying its own version (it
  already does: `_publishHaltedAnswerAsync`). How it stops depends on its release: one from #2588 on pauses (a
  Warning); v0.4521.0 and every release before #2588 halts (an Error, `pair_halts` counted, and the Critical alert if
  it stays halted past `HaltedAlertAfter`), as `OurStamp_AtTheNewestVersion_IsHaltedByTheOldCodeAsync` shows. We learn
  the version from that answer, the next ask matches, and the old peer resumes (its existing Information line). One
  stop-and-resume per pair per restart of the new side, only while old peers exist (decision N4).
- **A peer with no fingerprint** (v0.2626.0 and earlier): its implied version is semantics 1, below our floor. No
  shared version: the pair stays halted, as today.

### The verdict

```
negotiate(mine, theirs):
  if theirs is null                              -> NoFingerprint (halted, as today)
  sem = min(mine.maxSem, theirs.maxSem); if sem < max(mine.minSem, theirs.minSem) -> NoSharedVersion
  sql = min(mine.maxSql, theirs.maxSql); if sql < max(mine.minSql, theirs.minSql) -> NoSharedVersion
  my hashes   = my rules in form(sem)
  their hashes = theirs.Types if theirs.SemanticsVersion == sem, else theirs.Forms[sem]
                 (missing form while sem is in their range: NoSharedVersion for safety, logged as a malformed stamp)
  differing shared types -> TypeRules (halted, as today)
  else Agreed at (sem, sql)
```

`RulePairVerdict` gains `Negotiated (Semantics, EligibilitySql)`. `RulePairHaltReason` gains `NoSharedVersion = 5`.
`SemanticsVersion = 2` and `EligibilitySqlVersion = 3` stay in the enum (stored halt rows and old metrics read them) and
are no longer produced.

`TypeRules` gains `Canonical(int semanticsVersion)` and `Hash(int semanticsVersion)`, one frozen text form per
semantics version, beside the current parameterless ones (which use the current version). The v2 form is the v0.4521.0
text byte for byte, held by golden hashes computed at that tag.

## 3. Reusing stored digests, seals and epochs under an older version (the hard part)

### The rule: every rule step declares its downgrade class

A new rule version is accepted only with a declared class, in a ledger in `Whizbang.Rules`
(`rule-versions.txt`: axis, version, class, the rules-library version that introduced it, the issue). The class says
what answering under the previous version costs:

| Class | Meaning | Cost of answering under the older version | Existing steps |
| --- | --- | --- | --- |
| **A. Form only** | the digest fold is unchanged; only the per-type rule text or a per-type rule changed, which the type hash already carries | nothing: same stored folds, older hash form | semantics 2 to 3 |
| **B. Receiver-local** | changes only what a receiver drops from both sides of its own comparison; the origin's answers are unchanged | nothing | SQL 1 to 2 |
| **C. Enumerable delta** | changes the origin's answer for a set of events that an index enumerates | per answer: fold the delta rows inside the answered window in or out (`answer_M = answer_N xor fold(delta in window)`); cost is the delta in the window, never history | none yet |
| **D. History-wide** | changes what every digest means | only by maintaining a second fold on every write, or a full refold | semantics 1 to 2 |

- **Classes A and B** reuse everything: stored stream digests, sealed epochs, the held fold, checkpoint counts and the
  answer cache are valid under every version of the range. This is everything today.
- **Class C** is how a future answer-changing rule ships: with its delta index and a delta function
  (`_wh_rule_delta_<axis>_v<N>(window...)`, `<docs>`/`<tests>` tagged, both drivers), and the compute paths gain a
  version parameter at that time, not before (no unwired parameters now). Cost scales with the delta in the window.
- **Class D** cannot keep an older version without an extra write on the hot path (forbidden) or a refold that scales
  with history (forbidden). So a class D step **is** dropping every older version on its axis, and needs the owner's
  approval like any drop (decision N2). The ledger records it.

A guard test fails a version without a class, a class C version without its delta function and its test, and a class
D version without an approval reference.

### Sealed epochs are never re-verified because a peer is older

A seal records that a window matched under the version in force when it was compared. Negotiating down does not lower
it, on either side, and nothing about the seal records the version (decision N6). For classes A and B this is exact (the
data is the same). For class C the seal is a verdict already reached; only windows above the seal compare under the
negotiated version. Seals still move only for the reasons they move today: a rewrite, a local rule change (the #2365
note, which keeps noting this service's own max fingerprint), or a real divergence.

### Recompute cost, summed up

Today: zero. Future class C: the delta rows inside each answered window. Never history, never epochs below the seal.

## 4. Versioned eligibility SQL

Already in place since #2588: each SQL version keeps its own tokens (`__DIGEST_ELIGIBLE__` v1 frozen, `_V2__` current)
and `EligibilitySql` keeps every version's text, held by the golden hash. Because SQL 1 to 2 is class B, no function
runs the v1 text, and none is added. What is added is a test that runs both texts over the same origin store (with
flagged received rows present) and proves the origin's answers are equal; that is the lock on the class B claim, and it
fails the day a local-lane row could carry the flag (section 9 notes the one path to watch). A class C SQL step later
adds its delta function beside the current readers; the readers are never duplicated per version.

## 5. Upgrade or downgrade of either side mid-comparison

- **Every message is admitted on its own stamp.** A paged answer, a drill-down chain or a resume cursor whose pages
  arrive under different negotiated versions is consistent for classes A and B, because the data is the same under both.
- **For class C (future):** a comparison (one audit ask and its chain) is pinned to the version of its first answer; a
  page under another version ends that comparison with no verdict (undecided, never a mismatch), and the next cycle asks
  again. The consumer's admit checks the answer's version against the comparison's, a field compare.
- **A peer upgrades:** its next message advertises a wider range; the pair moves up (Information line, counter). Nothing
  is recomputed.
- **A peer downgrades** to a release that lacks the negotiated version: the next message negotiates down, or, below our
  floor, the pair pauses with a clear report.
- **This service is rolled back below #2588 with exclusions marked:** a property of #2588, not of negotiation. The
  schema keeps the v2 SQL (migrations do not roll back), and the old binary does not subtract the exclusion adjustment,
  so buckets holding excluded events the origin still holds compare as mismatched. Operator note in the docs: unmark
  before such a rollback. No code change proposed.
- **Restart:** the learned per-peer version is in memory; see N4.

## 6. Metrics, logs and health

- `IntegrityPairState` gains `Negotiated` and the peer's ranges. The `pair_state` gauge keeps its states
  (`agreed | halted | paused`); an agreed pair below this service's max is still `agreed`.
- New gauge `whizbang.stream_integrity.pair_rules_version{peer, side, axis}`: the negotiated version (cardinality: pairs
  times 2).
- New counter `whizbang.stream_integrity.pair_rules_version_changes{side, direction=down|up}`.
- Logs: Information when a pair's negotiated version changes ("compares under semantics 2, eligibility SQL 1; this
  service supports up to 3 and 2; the peer runs an older release"), once per change, never per message.
- No shared version: reason `no_shared_version`, the existing `paused` state, Warning naming both sides' ranges and
  which side must upgrade, the existing alert after `PairGuard:HaltedAlertAfter` (decision N5).
- `wh_integrity_pair_halts` gains nullable `peer_min_semantics_version`, `peer_max_semantics_version`,
  `peer_min_eligibility_sql_version`, `peer_max_eligibility_sql_version` (new migration, number taken at implementation
  time after the highest on develop and in open PRs; written only when a halt opens, so no hot-path write).
- The startup settings report lists the supported ranges.

## 7. Guard tests (strict red/green; each RED before its code)

1. **Negotiation table** (unit, `Whizbang.Rules`): every combination of ranges, overlapping and not, per axis; null
   peer; missing form; malformed range (min above max); a retired type's sentinel against a declared and a retired peer.
2. **The standing rule, parameterized from the ledger** so a new version adds its cases with no test edit: for every
   supported older version V, a two-service test (two schemas, one database, the existing `TwoServicePairGuardTests`
   shape) where one side is stamped at V and the other runs the current release: the pair agrees at V, a type-level
   compare, a windowed compare, a drill-down and a checkpoint all match with no repair and no position ask, and a
   positive control (one real divergence) is still found and repaired.
3. **An old peer understands us**: the v0.4521.0 `RuleFingerprint` shape and its `RuleSet.CompareWith`, frozen in the
   test project with the tag's blob ids recorded, plus JSON fixtures serialized from the real types at that tag
   (decision N7). Our stamp, addressed to a (2, 1) peer, deserializes under the old shape and agrees under the old
   compare. The old shape's messages are understood by us.
4. **Forms are frozen**: golden hashes of reference types in the v2 form equal the hashes v0.4521.0 computed.
5. **Class B lock**: both SQL texts over one origin store with excluded received rows give equal origin answers,
   checkpoint counts and redelivery selections; a local-lane row carrying flag 256 fails it.
6. **Ledger guard**: every version between the floor and the max is in the ledger with a class; the floor cannot rise
   without a dropped line carrying an approval reference; supported ranges in code equal the ledger.
7. **Learn and converge**: an old-shape origin that stops a first ask at the wrong version, then agrees on the second,
   with the learned version used; signal-based (the halted answer's arrival), no timing.
8. **Broadcast**: a checkpoint read by a new consumer negotiates from ranges and forms; read by an old-shape consumer it
   agrees when the primary matches (N3).
9. **Observability**: the gauge, the counter, the change log line once per change, and the halt row's range columns.
10. Coverage: 100% line and branch of new code, numbers in the PR.

## 8. Estimate

About 7 engineering days. Rules library (ranges, forms, sentinel, negotiation, ledger and its guard): 1.5. Wire and
stamping per peer and per broadcast: 1.5. Guard states, logs, metrics, halt columns and migration: 1.5. Compatibility
tests (old-peer fixtures, two-service matrix per supported version, class B SQL lock): 2. Docs page update (the pair
guard section and an "upgrading services separately" section, with the design choices linked to their tests): 0.5.

## 9. Overlap with the open integrity bugs (owned by another session; not fixed here)

- **#2813** (multi-chunk answers never advance a seal): section 5's "each page is admitted on its own stamp" touches
  the same chunk loop. No conflict, but whoever lands second rebases the receptor.
- **#2816** (the answering side records a consumer seal from continuation windows): N6 keeps seals version-free, so no
  interaction beyond the same receptor.
- **#2818** (unknown answers keep a window undecided): independent; the class B argument relies on #2588's rule that a
  local-lane row never carries the exclusion flag. Any fix that moves rows between lanes (reattribution, 599-style
  restoration) must clear or refuse the flag, and test 5 will catch it if not.
- **#2727, #2814, #2815, #2817**: no interaction.

## Decisions for the owner

- **N1. The floor.** Support semantics 2..3 and eligibility SQL 1..2. Releases before the fingerprint (v0.2626.0 and
  earlier) imply semantics 1, which is class D, so they keep halting as today. Options: (a) this floor; (b) also treat
  a no-fingerprint peer as (1, 1) and support it, which needs a second fold on every write (forbidden by the hot-path
  rule). **Recommend (a).**
- **N2. Step classes as a rule.** Every future rule version declares class A, B, C or D, and a class D step counts as
  dropping every older version on its axis, so it needs your per-version approval. Options: (a) adopt; (b) allow class
  D with a one-time background refold per pair (cost scales with history). **Recommend (a).**
- **N3. A checkpoint's primary stamp** (an old consumer reads only that; new consumers negotiate from the ranges).
  Options: (a) the floor, (2, 1): matches the stable releases; an old consumer on an alpha-only version such as (3, 1)
  stops on each checkpoint and resumes on each answer, so it keeps comparing manifests but skips checkpoint
  verification and logs a stop per checkpoint (a pause on a release from #2588 on, an Error halt before it); (b) the lowest version negotiated with any consumer seen recently,
  the floor until one is seen: same as (a) when only stable releases are old, and right for a fleet whose oldest
  consumer is an alpha; (c) this service's max: every old consumer skips checkpoints. **Recommend (b).**
- **N4. Remember the per-peer version across a restart?** Options: (a) memory only: a new side's first ask after a
  restart may stop an old peer once (a Warning pause on a release from #2588 on; on v0.4521.0 and earlier an Error
  halt, corrected 2026-12-04 after the decision), then an Information resume one audit cycle later, and only while old
  peers exist; (b) a small table written on change and read once at start. **Recommend (a)**; (b) is half a day if the
  pause line on old peers is unwelcome.
- **N5. No shared version** reports as `paused` (Warning, alert after `HaltedAlertAfter`) rather than `halted` (Error),
  since one side must upgrade, as #2588 chose for version differences. A missing fingerprint stays `halted`.
  **Recommend as stated.**
- **N6. Seals stay version-free.** A seal is never lowered or re-verified because a peer negotiates down, and no seal
  row records the version. Options: (a) as stated; (b) record the version on each seal (one more column on a write
  that already happens, useful for audits). **Recommend (a).**
- **N7. How "an old peer understands us" is proven.** Options: (a) freeze the v0.4521.0 compare code and wire shape in
  the test project, with JSON fixtures serialized from the real types at that tag; (b) reference the published
  `Whizbang.Rules` 0.4521.0 package under an extern alias in one compatibility test project (runs the real old code,
  but brings a second version of our own package into the build). **Recommend (a).**

## Owner answers (2026-12-04)

- **N1.** Floor semantics 2..3 and eligibility SQL 1..2; releases without a fingerprint keep halting.
- **N2.** Downgrade classes A to D are a standing rule, kept in a ledger with a guard test; a class D step needs the
  owner's approval.
- **N3.** (b) A checkpoint is stamped at the lowest version negotiated with any consumer recently, the floor until one
  is seen.
- **N4.** (a) The per-peer version is kept in memory only.
- **N5.** No shared version is `paused` (Warning, then the alert); a missing fingerprint stays `halted`.
- **N6.** (a) Seals do not record the version. Locked by
  `TwoServiceRuleNegotiationTests.ASealReachedUnderTheNewestVersion_IsNeitherLoweredNorRechecked_WhenThePairNegotiatesDownAsync`.
- **N7.** (a) The v0.4521.0 compare code and wire shape are frozen in the tests, with fixtures built from the real types
  at that tag.

## As built (feat/integrity-rule-negotiation-2615)

- **Rules library** (rules version 4.1.0): `RuleVersion`, `RuleVersionRange`, `RuleVersionSupport` (`Current` is
  semantics 2..3, SQL 1..2), `RuleStamp`, `RuleNegotiation.Negotiate`; `TypeRules.Canonical(int)` and `Hash(int)` with
  the frozen semantics 2 form and the retired-type marker; `RulePairHaltReason.NoSharedVersion`;
  `RulePairVerdict.Negotiated`. The ledger is `src/Whizbang.Rules/rule-versions.txt`, held to the code by
  `RuleVersionLedgerTests`.
- **Wire**: `RuleFingerprint` gains `Min/MaxSemanticsVersion`, `Min/MaxEligibilitySqlVersion` and `Forms`
  (`RuleHashForm`), `From(primary, supported, otherForms)` and `ToStamp()`; a malformed range or a form that does not
  line up with the types is not believed.
- **Source**: `IRuleFingerprintSource` is now `Supported` plus `RulesFor(types, semanticsVersion)`; the one-argument
  `RulesFor` is an extension at the newest version. `CatalogRuleFingerprintSource` hashes each form once.
- **Guard**: `Stamp` is replaced by `StampFor(peer, side, types)` (the version last negotiated with that pair, else the
  newest) and `StampBroadcast(types)` (checkpoints: the oldest version negotiated with a consumer seen within
  `PairGuard:BroadcastVersionLookback`, default 1 day, else the floor). Every call site names its peer. The pair state
  keeps `LastSeen` and `PeerSupport`; a halt record keeps `PeerSupport`.
- **Storage**: migration 906 adds the peer's range columns to `wh_integrity_pair_halts` and a recorder of its own name,
  `wh_integrity_pair_halt_record_with_range` (a second arity of 535's recorder is refused by the overload guard);
  535's recorder stays for rolling deploys. The Dapper driver keeps no
  halt history (the interface default), as before #2615.
- **Metrics and logs**: gauge `whizbang.stream_integrity.pair_rules_version{peer,side,axis}`, counter
  `whizbang.stream_integrity.pair_rules_version_changes{side,direction}`, log event 8 (Information) on a change of
  version, log event 6 (Warning) rewritten to name both ranges and which side must upgrade.
- **No data path changed**: every supported step is class A or B, so no digest, epoch, seal or count is computed
  differently; the compute paths take no version parameter (that arrives with the first class C step).

**Correction (2026-12-04).** Earlier drafts said an old peer "pauses" on a first ask stamped at the wrong version. Only
releases from #2588 on pause (a Warning). v0.4521.0 and every earlier release with a fingerprint halt the pair: an
Error, the `pair_halts` counter, and the Critical alert once it stays halted past `HaltedAlertAfter`. Either resumes on
the next ask, which is stamped under its version. Operators of a fleet with such releases may see one Error halt per
pair after each restart of a service on this release.
