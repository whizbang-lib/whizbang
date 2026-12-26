# Round 20 a: docs notes for #3312 and #3148

For the docs site and the CHANGELOG. Remove this file when both are applied.

## Page: resilience/stream-integrity, section "A removed count with no event behind it"

Replace the paragraph on the pace of the audit (1621, #3237) with:

> The audit checks one group per statement and saves its place with each one, so a pass keeps everything it did whatever a
> group costs. A pass checks at least one group and starts no further group once either budget is spent:
>
> | Setting (`Whizbang:StreamIntegrity:DoubledDigestBucketRepair:`) | Default | Bounds |
> |---|---|---|
> | `RemovedRowCheckRowsPerCycle` | `10000` | the removed rows and recorded events of the groups checked |
> | `RemovedRowCheckMaxDuration` | `00:00:10` | the time the pass runs for, read between groups |
>
> What a group costs is set by its digest buckets and the events of its streams, not by its removed rows, which is why time is
> a budget of its own. Keep it below the connection's command timeout (30 seconds by default), which bounds one group.
>
> A group whose check reaches the command timeout as the first of a pass is set aside: the audit goes on behind it, logs a
> warning that names the group as not checked, and keeps a row for it in `wh_removed_row_findings` with the shape
> `unchecked`. One that times out later in a pass is tried first in the next pass, with the whole pass to itself.
>
> If the audit fails for any reason, the give-back and the rebuild of the same cycle still run. The step then fails with the
> audit's error, so the maintenance worker logs and counts it.

Add below it:

> A group that was set aside is tried again automatically. The audit visits every group once; when it has, each following pass
> laps over the groups still marked `unchecked`, for at most `RemovedRowCheckMaxDuration`, and tries each of them once per lap. When a try
> finishes, what it finds replaces the `unchecked` row, or removes it when the group balances. When it runs out of time again
> the group waits for the next lap: the try is logged at Information, there is no second warning, and the step does not fail.
>
> A lap can follow the last one in the next maintenance pass. A group that never finishes in time therefore costs up to one
> command timeout per lap, so a group that stays `unchecked` is worth a look: raise the maintenance connection's command
> timeout, or check it once by hand with a longer one, at any time:
> `SELECT * FROM wh_check_removed_row_group('<origin>', '<tenant>', '<type>', now());`

## Page: resilience/stream-integrity, configuration reference

Add `DoubledDigestBucketRepair:RemovedRowCheckMaxDuration` (`TimeSpan`, default `00:00:10`, must be positive).

## Page listing the framework's concurrent indexes

Add `idx_stream_digests_carried` on `wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id)` where
`carried_at IS NOT NULL`: a group's carried buckets, for the removed-row audit. Built concurrently after the migrations.

## CHANGELOG, Fixed / Storage

- **The removed-row audit keeps its progress and finishes on a large store (#3312).** One statement checked every group the
  row budget allowed and saved its place at the end, so on a store with few removed rows and costly groups it ran into the
  command timeout, lost everything, and did the same in every cycle; its failure also skipped the give-back and the rebuild
  behind it. Each group is now checked and saved on its own, a pass stops after
  `Whizbang:StreamIntegrity:DoubledDigestBucketRepair:RemovedRowCheckMaxDuration` (default 10 seconds), a group that reaches
  the command timeout with a pass to itself is set aside, reported once and tried again on every later lap, and a failed audit no longer skips the repairs. The
  check itself reads only the group's own streams instead of the whole event store, helped by a new index built in the
  background after the upgrade (`idx_stream_digests_carried`). No action is needed.
- **The return of other services' events to their writers no longer JIT-compiles every call (#3148).** Each page of the walk
  spent hundreds of milliseconds compiling a read of a few dozen buffers. No action is needed.
