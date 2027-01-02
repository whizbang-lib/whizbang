// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Workers;

/// <summary>
/// Rejects a <see cref="ClaimWorkerOptions.MinimumWorkShare"/> that is not above zero and at most a half (#3007), a
/// <see cref="ClaimWorkerOptions.InFlightDrainMaxAgeSeconds"/> or <see cref="ClaimWorkerOptions.RepeatStallWarningSeconds"/>
/// below one second (#3218, #3495), and a <see cref="ClaimWorkerOptions.NotifyHealthyPollingIntervalMilliseconds"/> below
/// its minimum (#3495), where the options are read, naming each configuration key.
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
    if (options.NotifyHealthyPollingIntervalMilliseconds < ClaimWorkerOptions.MINIMUM_NOTIFY_HEALTHY_POLLING_INTERVAL_MILLISECONDS) {
      failures.Add(
        "Whizbang:Workers:Claim:NotifyHealthyPollingIntervalMilliseconds must be at least "
        + $"{ClaimWorkerOptions.MINIMUM_NOTIFY_HEALTHY_POLLING_INTERVAL_MILLISECONDS.ToString(CultureInfo.InvariantCulture)} (was "
        + $"{options.NotifyHealthyPollingIntervalMilliseconds.Value.ToString(CultureInfo.InvariantCulture)}); it is the longest an "
        + "instance goes without claiming while nothing wakes it, and every instance claims this often for as long as it runs.");
    }
    if (options.RepeatStallWarningSeconds < 1) {
      failures.Add(
        $"Whizbang:Workers:Claim:RepeatStallWarningSeconds must be at least 1 (was {options.RepeatStallWarningSeconds.ToString(CultureInfo.InvariantCulture)}); "
        + "it is how long the claim loop may keep offering the same work again before it warns that the work is not completing.");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
