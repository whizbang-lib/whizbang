// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Messaging;

/// <summary>
/// How long the framework's own receptors that do long work inline may run (#3427). Each is registered with a
/// long-running declaration (<see cref="LongRunningExecution.Inline"/>) whose maximum is the value here, so a received
/// command's inbox row keeps its lease for that long instead of the default renewal cap, and the handler is canceled
/// and the message retried when the maximum is reached. Bound from <c>Whizbang:BuiltInReceptors</c>.
/// </summary>
/// <remarks>
/// Every value must be positive: a maximum cannot be turned off, so a run that never returns is still stopped. A value
/// is read when the receptor is registered, at startup.
/// </remarks>
/// <docs>fundamentals/receptors/long-running-receptors#the-frameworks-own-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/BuiltInReceptorOptionsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:BuiltInReceptorOptions_EveryKeyBindsAsync</tests>
public sealed class BuiltInReceptorOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:BuiltInReceptors";

  /// <summary>
  /// The longest a re-wrap of a body store's offloaded-body keys may run
  /// (<c>Whizbang__BuiltInReceptors__OffloadedBodyKeyRewrapMaxDuration</c>). Default 24 hours: the run walks every
  /// body the store holds. A run that is stopped starts again from the first body and skips those already on the
  /// current key.
  /// </summary>
  public TimeSpan OffloadedBodyKeyRewrapMaxDuration { get; set; } = TimeSpan.FromHours(24);

  /// <summary>
  /// The longest one scheduled stream-integrity check may run
  /// (<c>Whizbang__BuiltInReceptors__ScheduledIntegritySweepMaxDuration</c>). Default 4 hours: the full-history
  /// comparison walks the service's stored streams.
  /// </summary>
  public TimeSpan ScheduledIntegritySweepMaxDuration { get; set; } = TimeSpan.FromHours(4);

  /// <summary>
  /// The longest one scheduled prefix truncate may run
  /// (<c>Whizbang__BuiltInReceptors__ScheduledPrefixTruncateMaxDuration</c>). Default 1 hour: a truncate that archives
  /// uploads the stream's whole prefix, and the destruction hooks run with it.
  /// </summary>
  public TimeSpan ScheduledPrefixTruncateMaxDuration { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The longest one perspective rebuild command may run in its handler
  /// (<c>Whizbang__BuiltInReceptors__PerspectiveRebuildMaxDuration</c>). Default 24 hours: on a host with no background
  /// rebuild queue and no multi-stream store the rebuild runs where the command is handled and replays the whole store,
  /// and a run that is stopped starts again from the beginning. A rebuild that is queued or routed to the streams'
  /// owners returns at once and never comes near the maximum.
  /// </summary>
  public TimeSpan PerspectiveRebuildMaxDuration { get; set; } = TimeSpan.FromHours(24);

  /// <summary>The options a host bound, or the defaults for a host that registers none.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The options in force.</returns>
  public static BuiltInReceptorOptions From(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return services.GetService<IOptions<BuiltInReceptorOptions>>()?.Value ?? new BuiltInReceptorOptions();
  }

  /// <summary>
  /// The inline long-running declaration for a maximum set here. A value that is not positive is refused by name, at
  /// startup, instead of registering a receptor with no time to run.
  /// </summary>
  /// <param name="maxDuration">The configured maximum.</param>
  /// <param name="settingName">The property the maximum was read from, named in the refusal.</param>
  /// <returns>The declaration the receptor is registered with.</returns>
  /// <exception cref="InvalidOperationException">The maximum is zero or negative.</exception>
  public static LongRunningDeclaration Declare(TimeSpan maxDuration, string settingName) =>
    maxDuration > TimeSpan.Zero
      ? LongRunningDeclaration.Inline(maxDuration)
      : throw new InvalidOperationException(
        $"{SECTION}:{settingName} is {maxDuration}. It must be a positive duration: a built-in receptor's maximum cannot be zero, negative or turned off.");
}
