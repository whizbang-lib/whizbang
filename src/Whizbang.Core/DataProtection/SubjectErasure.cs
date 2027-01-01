// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// One entry of a key store's erasure feed (#2980): a destroy that removed at least one key, in the order the store
/// committed it. Every service follows the feed from a cursor of its own, so a service that was down when a subject was
/// erased catches up when it starts, and nothing is lost when a notification is missed.
/// </summary>
/// <remarks>
/// A destroy appends its entry in the same transaction that removes the keys, so the store never holds one without the
/// other; a dry run, and a destroy that matched nothing, append nothing. Sequences are gap-free and in commit order per
/// key store: a follower that has applied <c>n</c> has seen every erasure at or below <c>n</c>.
/// </remarks>
/// <param name="Sequence">The entry's position in the feed, from 1, gap-free.</param>
/// <param name="Selector">The selector the destroy was given.</param>
/// <param name="Removed">The keys the destroy removed.</param>
/// <param name="ErasedAt">When the key store committed the destroy, on its own clock.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-feed</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreErasureFeedTests.cs</tests>
public sealed record SubjectErasure(
  long Sequence, SubjectKeySelector Selector, IReadOnlyCollection<SubjectKeyRef> Removed, DateTimeOffset ErasedAt);
