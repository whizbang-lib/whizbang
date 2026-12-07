// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT
#pragma warning disable // RED stub

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>RED stub.</summary>
public sealed class SchemaInitializationOptionsValidator : IValidateOptions<SchemaInitializationOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, SchemaInitializationOptions options) => ValidateOptionsResult.Success;
}
