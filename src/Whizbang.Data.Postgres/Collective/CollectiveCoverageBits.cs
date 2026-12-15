// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Reads the treatments back out of an apply's recorded <c>coverage</c> (#3028 addendum A.4): two bits each, soft-deleted in
/// bits 0 and 1, as <see cref="ResolvedCollectiveOptions.Coverage"/> packs them.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
internal static class CollectiveCoverageBits {
  /// <summary>
  /// The soft-deleted treatment <paramref name="coverage"/> records. An apply that recorded none, or recorded it as zero,
  /// is one before options were recorded (payload version 0), whose behavior was <see cref="SoftDeletedRowTreatment.Apply"/>.
  /// </summary>
  /// <param name="coverage">The recorded coverage, or null.</param>
  /// <returns>The treatment.</returns>
  public static SoftDeletedRowTreatment SoftDeletedRows(short? coverage) =>
    (coverage.GetValueOrDefault() & 3) is var bits and > 0 ? (SoftDeletedRowTreatment)bits : SoftDeletedRowTreatment.Apply;

  /// <summary>
  /// The coverage an apply recorded before coverage was (payload version 0): soft-deleted records applied in place, and no
  /// treatment of a record away from its table, so a decision made under it is placed at its commit-order cut.
  /// </summary>
  public const short LEGACY = (short)SoftDeletedRowTreatment.Apply;

  /// <summary>
  /// What <paramref name="coverage"/> records for a record away from its table in the absence's state (#3028 addendum A.7):
  /// archived or dropped (kinds 2 and 3, bits 2 and 3) or evicted (kind 4, bits 4 and 5). <see cref="AbsentRowTreatment.Defer"/>
  /// or <see cref="AbsentRowTreatment.Skip"/>, or <see cref="AbsentRowTreatment.Inherit"/> where it recorded neither.
  /// </summary>
  /// <param name="coverage">The coverage.</param>
  /// <param name="kind">The absence's kind.</param>
  /// <returns>The treatment.</returns>
  public static AbsentRowTreatment AbsentRows(short coverage, short kind) =>
    (AbsentRowTreatment)((coverage >> (kind == 4 ? 4 : 2)) & 3);
}
