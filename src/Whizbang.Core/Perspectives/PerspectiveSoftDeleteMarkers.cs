// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>One model's pre-upgrade deletion marker (#3063), as its generated runner registers it.</summary>
/// <param name="PerspectiveName">The perspective, by the name its table is registered under.</param>
/// <param name="ModelType">The model.</param>
/// <param name="JsonName">The name the document stores the marker under.</param>
/// <param name="IsBool">Whether the marker is a flag (deleted when true) rather than a timestamp (deleted when set).</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
public sealed record PerspectiveSoftDeleteMarker(string PerspectiveName, Type ModelType, string JsonName, bool IsBool);

/// <summary>
/// The models that declare a <c>[SoftDeleteMarker]</c> (#3063), registered by their generated runners, which the
/// one-time backfill reads. No reflection: each registration is generated code.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/SoftDeleteConvergenceTests.cs:BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync</tests>
public static class PerspectiveSoftDeleteMarkers {
  private static readonly Lock _lock = new();
  private static readonly Dictionary<string, PerspectiveSoftDeleteMarker> _markers = new(StringComparer.Ordinal);
  private static volatile PerspectiveSoftDeleteMarker[] _all = [];

  /// <summary>Registers a perspective's model marker. Called by generated code.</summary>
  /// <param name="perspectiveName">The perspective, by the name its table is registered under.</param>
  /// <param name="modelType">The model.</param>
  /// <param name="jsonName">The name the document stores the marker under.</param>
  /// <param name="isBool">Whether the marker is a flag rather than a timestamp.</param>
  public static void Register(string perspectiveName, Type modelType, string jsonName, bool isBool) {
    ArgumentException.ThrowIfNullOrEmpty(perspectiveName);
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentException.ThrowIfNullOrEmpty(jsonName);
    lock (_lock) {
      _markers[perspectiveName] = new PerspectiveSoftDeleteMarker(perspectiveName, modelType, jsonName, isBool);
      _all = [.. _markers.Values];
    }
  }

  /// <summary>Every registered marker. A set once read does not change: a later registration is in the next read.</summary>
  public static IReadOnlyCollection<PerspectiveSoftDeleteMarker> All => _all;
}
