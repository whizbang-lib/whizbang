// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;

namespace Whizbang.Core.Messaging;

/// <summary>
/// #2865: where narrowing a window that did not match last stopped for an origin: the position at the seal is the first
/// unproven one. The fold is this service's own fold of that one position when it was pinned, and the exclusion mark is
/// what its integrity exclusions remove there or leave undecided (#2588). While the seal has not moved, neither the fold
/// nor the exclusion mark has changed (nothing this service holds there was repaired, placed, excluded or settled), and the pin is
/// younger than <see cref="StreamIntegrityOptions.MaxAskSkipMinutes"/>, the next audit asks nothing more to narrow it: the
/// origin's settled history below its head does not change without a new generation, which lowers the seal.
/// </summary>
/// <param name="Seal">The seal when it was pinned, which is also the pinned position.</param>
/// <param name="FoldLo">XOR of this service's digest lane 0 over the position's buckets.</param>
/// <param name="FoldHi">XOR of this service's digest lane 1 over the position's buckets.</param>
/// <param name="FoldCount">The events this service counts at the position.</param>
/// <param name="ExclusionLo">XOR of digest lane 0 over what this service's exclusions remove from the position.</param>
/// <param name="ExclusionHi">XOR of digest lane 1 over what this service's exclusions remove from the position.</param>
/// <param name="ExclusionCount">The events the exclusions remove there, with the marks still pending in the high 32 bits.</param>
/// <param name="PinnedAt">When it was pinned.</param>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.SealPin.cs</tests>
public sealed record IntegritySealPin(
  long Seal, long FoldLo, long FoldHi, long FoldCount, long ExclusionLo, long ExclusionHi, long ExclusionCount,
  DateTimeOffset PinnedAt);
