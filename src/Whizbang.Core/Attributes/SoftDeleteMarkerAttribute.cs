// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Declares the member a read model used to mark itself deleted before the framework owned soft delete (#3063): a
/// <see cref="bool"/> (deleted when true) or a nullable timestamp (deleted when set). Optional, and only for upgrading:
/// once, for the records stored before the upgrade, the framework moves every record whose marker says deleted aside as
/// a deleted record, keyed by the last event the record applied and dated at that event's time. From then on the model's
/// Apply returns <c>ModelAction.Delete</c>, and the marker is the model's own field like any other.
/// </summary>
/// <remarks>
/// The backfill runs once per table, automatically, when a model declares its marker; it is recorded so it never runs
/// again. A model declares at most one marker (WHIZ diagnostic).
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = true)]
public sealed class SoftDeleteMarkerAttribute : Attribute;
