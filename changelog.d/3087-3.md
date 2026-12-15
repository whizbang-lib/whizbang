---
category: Fixed
subsection: Audit
---
- **The received-stream re-sequence reads one window of streams per call, not the store (#3087).** Each window of the
  walk joined its streams to the event table, and under the generic plan a prepared caller settles into, or on a store
  whose statistics trail a bulk load, that join was a scan of the whole table: at production volume every window of a
  hundred streams read the store about twice. The window now finds its streams one index descent at a time and reads each
  stream's events by the stream's own index probe, whatever the statistics say (migration 1328). What it marks, its skip
  reasons and its order are unchanged.
