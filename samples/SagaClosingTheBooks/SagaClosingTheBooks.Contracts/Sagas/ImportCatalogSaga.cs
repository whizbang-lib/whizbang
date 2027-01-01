// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Sagas;

namespace SagaClosingTheBooks.Contracts.Sagas;

/// <summary>
/// Imports a catalog, one item per product. The declaration is the whole saga: the generator emits its events, its
/// service, its recovery receptors and its registration.
/// </summary>
/// <remarks>
/// <para>
/// <c>AbandonAfter</c> is required (WHIZ038): how long a run may go without an outcome before the framework abandons it
/// and rolls it back. Two days is the longest a catalog import is allowed to take; size it from measured run durations,
/// because a run open past it is abandoned. The deadline is fixed from the run's initiation and is not moved by
/// progress or by a re-drive.
/// </para>
/// <para>
/// <c>[SignalsOutcome]</c> asks for a commit when the run completes and a rollback otherwise. A canceled or abandoned
/// run is always rolled back, with or without it.
/// </para>
/// </remarks>
[Saga("ImportCatalog", AbandonAfter = "2.00:00:00")]
[SignalsOutcome]
public partial class ImportCatalogSaga;
