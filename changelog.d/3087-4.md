---
category: Fixed
subsection: Work coordination, perspectives & sagas
---
- **Each instance's heartbeat says its integrity capability level, and the fleet shows it (#3087).** The level an
  instance announces in its addressed-delivery hello decides which integrity asks it answers, but nothing showed which
  instances of a service ran which level during a rolling deploy. Every heartbeat now writes `integrity_level` in the
  instance's registry metadata, beside `stream_order_level` and the other markers, read from the same source the hello
  reads. The fleet section of `/whizbang/startup` shows it per instance (`integrityLevel`, absent for an instance of an
  earlier release), and the `whizbang.stream_integrity.instances_by_level` gauge counts the live instances at each
  level (attribute `level`; an earlier release counts as level 0), read each maintenance cycle by the
  `integrity-level-report` step (migration 1338). The marker is reported only; nothing waits on it.

  **Upgrade:** nothing to configure. `EFCoreWorkCoordinator` and `DapperWorkCoordinator` take the registered
  `IntegrityCapabilityAnnouncement` as an optional last constructor argument; the drivers pass it.
