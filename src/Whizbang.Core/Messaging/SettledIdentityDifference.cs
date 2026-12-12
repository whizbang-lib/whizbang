// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3010: a stream bucket recorded as a settled identity difference: it holds as many events as its origin's under other
/// identities, seen the same way by two audits (<see cref="IWorkCoordinator.IntegrityRecordSettledIdentityDifferencesAsync"/>).
/// </summary>
/// <param name="Key">The bucket.</param>
/// <param name="RecordedNow">True when this call recorded it; false when an earlier call did, with the same digests. Either
/// way it is left out of the report; it is warned about only when recorded.</param>
/// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs</tests>
public sealed record SettledIdentityDifference(IntegrityRepairLedger.DivergenceKey Key, bool RecordedNow);
