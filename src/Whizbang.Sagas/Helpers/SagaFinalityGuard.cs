// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>The finality claim convention.</summary>
public static class SagaFinalityGuard {
  /// <summary>Builds the finality claim key.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run.</param>
  public static string ClaimKey(string sagaName, Guid sagaId) => SagaCompletionGuard.ClaimKey(sagaName, sagaId);

  /// <summary>The holder id naming an ending.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run.</param>
  /// <param name="ending">The ending.</param>
  public static Guid HolderId(string sagaName, Guid sagaId, SagaStatus ending) => throw new NotImplementedException($"{sagaName}{sagaId}{ending}");
}
