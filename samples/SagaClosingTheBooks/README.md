# Saga Closing the Books Sample

A saga, declared once, showing how a run ends and what happens after. Compiles standalone; it is the shape of the code a
consuming service writes.

## What this sample shows

- **The declaration** (`SagaClosingTheBooks.Contracts/Sagas/ImportCatalogSaga.cs`, with the application's other contracts): `[Saga("ImportCatalog", AbandonAfter = "2.00:00:00")]`. Every
  saga declares how long a run may go without an outcome; a saga without it does not build (WHIZ038).
- **Cancel** (`Operations/CatalogImportOperations.CancelAsync`): rolls the run back at once and refuses new work; the
  run closes once its in-flight items are quiet.
- **Abandonment**: nothing to call. When a run reaches its `AbandonAfter` with no outcome, the framework abandons it,
  rolls it back and closes it. The projection applies `SagaAbandonedEvent`.
- **The stalled state** (`ReDriveStalledAsync`): the watchdog giving up is a stall, not an ending. An operator may
  re-drive a stalled run until its deadline.
- **Closure**: the framework publishes `SagaClosedEvent`, the run's books, once its ending's follow-ups are done. The
  projection applies it with `SagaApplyHelper.TrackClosed`; after the run's progress is reclaimed, it is all a rebuild
  sees.
- **Start over** (`StartOverAsync`): a closed run is never revived; it is started over as a new run linked to it.
- **The projection** (`Projections/ImportCatalogRunProjection.cs`) applies every ending. Leave one out and the build
  warns (WHIZ047).

See the docs page `fundamentals/sagas/closing-the-books`.
