# Round 20, worker c: docs-site and changelog text (#2977, #3253)

## Docs site

### resilience/stream-integrity

**New section, after "A whole-type answer is judged once all of it is in" (anchor `an-answer-that-left-something-out`):
"An answer that left something out gives up on nothing"**

> An answer to a whole-type request that brings nothing new normally marks the type as one repair cannot change: the origin
> sent everything it has, and it was all here. That holds only for an answer that carried everything. An answer also ends
> early or incomplete:
>
> - it reached the origin's event cap (`MaxEventsPerRequest`),
> - it reached the origin's archive read budget (`MaxArchiveObjectsPerAnswer`, `MaxArchiveBytesPerAnswer`),
> - an archive object could not be read, or its positions are not recorded yet,
> - an event is over the transport's message size limit and no body store takes it.
>
> The last bundle of such an answer says so (`RedeliveryComposite.AnswerMoreRemains`). The consumer counts the type as
> answered and does not mark it: what the answer brought says nothing of what it left. The type is asked for again on its
> back-off, within its repair budget, and the audits meanwhile compare its streams and ask for the ones that differ by
> name, which reads only the archive objects that hold them.
>
> The field is additive. A consumer on an earlier release ignores it, and an origin on an earlier release never sets it, so
> answers between mixed releases are judged as before.

**Section "Repair reads the archive through" (anchor `repair-reads-the-archive-through`), add after the paragraph on
partial streams:**

> A stream whose earlier history is archived and whose latest events are still live is carried by two kinds of bundle: the
> archived part first, then the live part. Each names the stream as carried only in part, so neither alone gives up on it.

**Section "Paced backfill" (anchor `paced-backfill`), replace the sentence on the head:**

> Each window answer also says how far the type's history reaches at the origin (`HeadCommitSequence`), live or archived,
> which is what the estimate of what remains is measured against.

### contributors: testing (flaky tests)

Link to the new Pattern 13 in `ai-docs/flaky-tests.md`: "The last tests of a long run pay for what the first ones left in
memory", with the way to find the holder (a live heap reading twice, then `gcroot`).

## CHANGELOG

### Fixed

- **A redelivery answer that left something out no longer gives up on a type (#2977).** An answer cut by the origin's
  archive read budget or event cap, or that skipped an archive object it could not read, could mark the whole type as one
  repair cannot change when everything it did carry was already present. The type stayed reported and pinned the origin's
  seal until its given-up back-off passed. The answer's last bundle now says that something was left behind, and such an
  answer never marks a type (migration 1680).
- **A stream archived in part is no longer given up on from its archived part (#2977).** For a stream whose prefix is
  archived and whose tail is live, the bundle that carries the archived part now names the stream as carried in part, as
  the live bundle already did.
- **A backfill window's head counts archived history (#2977).** The estimate of what remains read only the live event
  store, so it was too low, or missing, when the origin's newest events of a type were archived.
- **The JSON metadata built for a set of serializer options is released with the options (#3253).** The registry kept it in
  process-wide dictionaries keyed by the options' hash code. A process that makes options repeatedly held every one of
  them, close to a megabyte each, and two with the same hash code would have shared metadata bound to one of them.
  `JsonContextRegistry.QuarantinedDerivedTypes` now names each type once per base rather than once per set of options.

### Tests

- **A long run of the EF Core Postgres tests no longer runs out of memory (#3253).** The process kept Npgsql's pools, with
  their type catalogs, for the databases of every finished test, beside the JSON metadata above. The class that runs last,
  the cleanup and integrity matrix, timed out on ordinary statements and then lost its process to the out-of-memory
  killer. A test database now takes its pools with it when it is dropped.
