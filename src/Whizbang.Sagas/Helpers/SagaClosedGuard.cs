// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>The closed claim key convention.</summary>
public static class SagaClosedGuard {
  /// <summary>Builds the closed claim key.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run.</param>
  public static string ClaimKey(string sagaName, Guid sagaId) => throw new NotImplementedException($"{sagaName}{sagaId}");
}
