---
category: Added
subsection: Audit
---
- **An operator can settle the identity-unresolved rows of an origin that will never name its children's ids (#3070).**
  Rows an origin's release never resolves (it never announced that it names composite children's ids, as a retired service
  never will) stayed unresolved with no timeout, by design. A new, explicit and audited command settles them:
  `IIdentityUnresolvedSettlement`, registered by both Postgres drivers, and the opt-in operator endpoint
  `POST /whizbang/integrity/identity-unresolved/settle` (`MapWhizbangIdentityUnresolvedSettlementEndpoints`). It requires the
  origin, a reason and who asked; records each row it releases as a loss (`lost_reason` `operator-settled`, with the note
  and the time, in the new `lost_note` column); audits each call in `wh_integrity_operator_settlements`; and settles at most
  `maxRows` (default 1,000, at most 10,000) a call, answering a cursor to resume from (migration 1313). Nothing settles
  them automatically. A settled row still explains its window as a loss does, and is released should the origin name the
  ids after all.
