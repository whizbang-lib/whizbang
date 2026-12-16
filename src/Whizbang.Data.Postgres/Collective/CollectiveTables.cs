// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The names of the collective tables (#3028) and of the function and sequence their statements share, so each statement and
/// the operational table registry name an object one way. The registry's guard fails when a name here is not a table of the
/// migrated schema.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalTableRegistryGuardTests.cs</tests>
internal static class CollectiveTables {
  /// <summary>The departures of rows from the live set and their returns.</summary>
  internal const string ABSENCES = "wh_collective_absences";

  /// <summary>One row per collective apply.</summary>
  internal const string APPLY_PROGRESS = "wh_collective_apply_progress";

  /// <summary>The handler fingerprints an apply is compared with.</summary>
  internal const string HANDLER_FINGERPRINTS = "wh_collective_handler_fingerprints";

  /// <summary>The legacy settling passes.</summary>
  internal const string LEGACY_SETTLES = "wh_collective_legacy_settles";

  /// <summary>The models a collective has stamped.</summary>
  internal const string MODELS = "wh_collective_models";

  /// <summary>The applies a recapture pass decides again.</summary>
  internal const string RECAPTURE_APPLIES = "wh_collective_recapture_applies";

  /// <summary>The recapture passes.</summary>
  internal const string RECAPTURES = "wh_collective_recaptures";

  /// <summary>The collectives whose payload retention removed.</summary>
  internal const string RETENTION_LOSSES = "wh_collective_retention_losses";

  /// <summary>The hot stamps.</summary>
  internal const string STAMPS = "wh_collective_stamps";

  /// <summary>The stamps of archived streams.</summary>
  internal const string STAMPS_ARCHIVE = "wh_collective_stamps_archive";

  /// <summary>The function that returns a model's key, registering the model when it is new.</summary>
  internal const string MODEL_KEY_FUNCTION = "wh_collective_model_key";

  /// <summary>The sequence that orders stamps.</summary>
  internal const string STAMP_SEQUENCE = "wh_collective_stamp_seq";
}
