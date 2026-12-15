---
category: Fixed
subsection: Audit
---
- **The misattributed-origin correction and the written-here restoration cost their batch, not the store, on a large
  consumer (#3087).** Each batch of either walk looked up its rows one at a time (a row's body, its staged form, the
  known service names and, for the restoration, the "unknown" answers of every row), so one call of a 5,000-row batch
  touched more buffers than a pass over the whole event table, and the return of other services' events from the local
  lane read the lane's types from every local row above the closed epochs on each call. A batch now reads its rows once,
  a commit-sequence range, with what it needs for them in one read each (migrations 1325 and 1326), and the lane's types
  come from the type index, one probe per type. The return now considers every type the store holds, a superset of the
  local lane's own, so a local row of another service's type that the epoch and tail reading missed (one that is not
  digested) is returned as well. Nothing to change.
