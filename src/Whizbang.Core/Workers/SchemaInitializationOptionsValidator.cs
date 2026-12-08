// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// Rejects a <see cref="SchemaInitializationOptions"/> retry setting no backoff could honor, naming its configuration
/// key (#2915): a negative <see cref="SchemaInitializationOptions.InitRetryDelay"/>, or an
/// <see cref="SchemaInitializationOptions.InitRetryMaxDelay"/> below it.
/// </summary>
/// <docs>data/turnkey-initialization</docs>
/// <tests>tests/Whizbang.Core.Tests/Notifications/DatabaseAvailabilityWiringTests.cs:SchemaInitializationOptions_ACeilingBelowTheDelay_IsRefusedAsync</tests>
public sealed class SchemaInitializationOptionsValidator : IValidateOptions<SchemaInitializationOptions> {
  private const string SECTION = "Whizbang:SchemaInitialization:";

  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, SchemaInitializationOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    if (options.InitRetryDelay < TimeSpan.Zero) {
      failures.Add(_failure(nameof(options.InitRetryDelay), "must not be negative; 00:00:00 retries at once", options.InitRetryDelay));
    }
    if (options.InitRetryMaxDelay < options.InitRetryDelay) {
      failures.Add(_failure(nameof(options.InitRetryMaxDelay), "must be at least InitRetryDelay", options.InitRetryMaxDelay));
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static string _failure(string key, string rule, object value) =>
    string.Create(CultureInfo.InvariantCulture, $"{SECTION}{key} {rule}; it is {value}.");
}
