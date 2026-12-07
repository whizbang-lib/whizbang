---
category: Fixed
subsection: Work coordination, perspectives & sagas
---
- **A maintenance lane connection gives back what heavy work cached by closing, not by a reset (#ISSUE).** A
  PostgreSQL backend keeps every function it compiled and every plan it cached until it exits, and `DISCARD PLANS`
  and `DISCARD ALL` free none of it: measured, a backend that ran one maintenance pass and one integrity sweep held
  about 12.7 MB and kept it for as long as it stayed open. Each maintenance lane slot now holds one unpooled
  connection, named for its slot in `pg_stat_activity`, and closes it after a heavy cycle and at its lifetime cap, so
  the backend exits and the memory is freed; a light loop's slot recycles only at the cap. Configured on the maintenance
  lane's options with `RecycleAfterHeavyCycle` (default `true`) and `MaxLifetimeSeconds` (default `600`, `0` for no
  cap). Nothing to change.
