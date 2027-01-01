// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// Rejects a <see cref="ClaimWorkerOptions.MinimumWorkShare"/> that is not above zero and at most a half (#3007), and a
/// <see cref="ClaimWorkerOptions.InFlightDrainMaxAgeSeconds"/> below one second (#3218), where the options are read,
/// naming each configuration key.
/// </summary>
/// <remarks>
/// A share of zero or less guarantees neither fresh nor re-taken work anything, which is the starvation the share exists
/// to stop; above a half, the two classes' guarantees together exceed the bound they share. An in-flight age of zero or
/// less would either hold no stream out of the re-offer or fall back to a default the operator did not choose.
/// Registered by <c>AddWhizbangWorkers</c> and checked at host start.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#fresh-and-re-taken-work</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimWorkerOptionsValidatorTests.cs</tests>
public sealed class ClaimWorkerOptionsValidator : IValidateOptions<ClaimWorkerOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, ClaimWorkerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    List<string> failures = [];
    var share = options.MinimumWorkShare;
    // NaN fails both comparisons, so it is refused with the rest.
    if (share is not (> 0 and <= 0.5)) {
      failures.Add(
        $"Whizbang:Workers:Claim:MinimumWorkShare must be above 0 and at most 0.5 (was {share.ToString(CultureInfo.InvariantCulture)}); "
        + "it is the share of each inbox claim and of the inbox dispatch consumers that fresh and re-taken work are each "
        + "guaranteed while both have work.");
    }
    if (options.InFlightDrainMaxAgeSeconds < 1) {
      failures.Add(
        $"Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds must be at least 1 (was {options.InFlightDrainMaxAgeSeconds.ToString(CultureInfo.InvariantCulture)}); "
        + "it is how long a stream a drain marked in flight stays out of the claim's re-offer while the drain neither "
        + "refreshes nor clears the mark.");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
