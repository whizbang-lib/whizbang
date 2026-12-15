---
category: Fixed
subsection: Audit
---
- **The perspective coverage audit no longer reads the whole event store in one statement (#3087).** On a store with no
  coverage gap, the walk visited every stream in a single query, reading each stream's events and probing its work items
  and cursors per event: on a store of 200,000 events, one call read about a hundred passes over the event table, and a
  larger store ran it into the command timeout. The walk now visits
  `Whizbang:StreamIntegrity:MaxCoverageWalkStreamsPerQuery` streams per query (default 50), and the audit runs the
  next page from the first stream the previous one did not visit, until it fills
  `MaxCoverageGapReportsPerAudit` or reaches the end of the store. One audit still covers the whole store, so a gap is
  reported as soon as before, while no single query's work grows with the store. Every exclusion (the collective sink,
  purged and evicted streams) and the resume after the last reported gap are unchanged.
