// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>RED stub (#3007).</summary>
public sealed class ClaimWorkerOptionsValidator : IValidateOptions<ClaimWorkerOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, ClaimWorkerOptions options) => ValidateOptionsResult.Success;
}
