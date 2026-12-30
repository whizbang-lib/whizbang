// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The scheduled re-sequence of received streams stored out of their origins' order (#1627), bound from
/// <c>Whizbang:ReceivedStreamResequence</c>. A late event of a received stream is stored after the events that arrived
/// before it and the read model is rewound, so a replay folds the origin's order; the scheduled repair then stores the
/// stream in that order too (<see cref="IReceivedStreamResequencer"/>), so a read by version agrees with the replay.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs</tests>
public sealed class ReceivedStreamResequenceOptions {
  /// <summary>The configuration section the options are bound from.</summary>
  public const string SECTION = "Whizbang:ReceivedStreamResequence";

  /// <summary>Run the repair in the maintenance cycle (<c>...:Enabled</c>, default true).</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>
  /// The pause after a lap has walked the whole store before the next lap starts (<c>...:Interval</c>, default 1 hour).
  /// A lap that stops at <see cref="MaxStreamsPerCycle"/> continues on the next maintenance cycle without waiting.
  /// Must be positive.
  /// </summary>
  public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The streams one batch (one transaction) examines (<c>...:BatchSize</c>, default
  /// <see cref="ReceivedStreamResequenceRequest.DEFAULT_BATCH_SIZE"/>). At least 1.
  /// </summary>
  public int BatchSize { get; set; } = ReceivedStreamResequenceRequest.DEFAULT_BATCH_SIZE;

  /// <summary>The most streams one maintenance cycle examines (<c>...:MaxStreamsPerCycle</c>, default 1000). At least 1.</summary>
  public int MaxStreamsPerCycle { get; set; } = 1000;

  /// <summary>The default <see cref="MaxRewindsPerPass"/>.</summary>
  public const int DEFAULT_MAX_REWINDS_PER_PASS = 100;

  /// <summary>
  /// What a cycle does with the streams it finds out of their origins' order (<c>...:Mode</c>, #2994). Default
  /// <see cref="ReceivedStreamResequenceMode.Declare"/>: store them and declare their rewinds, capped per pass.
  /// <see cref="ReceivedStreamResequenceMode.DryRun"/> only counts and logs what it would store and rewind, writing
  /// nothing; setting it back to Declare repairs on the next lap.
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs:ADryRunMode_AsksForADryRun_AndCountsWhatItWouldDeclareAsync</tests>
  public ReceivedStreamResequenceMode Mode { get; set; } = ReceivedStreamResequenceMode.Declare;

  /// <summary>
  /// The most perspective rewinds one maintenance pass declares in <see cref="ReceivedStreamResequenceMode.Declare"/> mode
  /// (<c>...:MaxRewindsPerPass</c>, default <see cref="DEFAULT_MAX_REWINDS_PER_PASS"/>, #2994). A re-sequenced stream
  /// rewinds every perspective that reads it; once received history is given its origin stream versions, many streams
  /// are re-sequenced at once, and the cap drains them over several passes without flooding the workers. The walk stops
  /// at the stream that would pass it and resumes there on the next pass. Zero or less declares none, and the walk waits.
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs:ADeclareMode_PassesTheCapOnRewinds_AndResumesWhereItStoppedAsync</tests>
  public int MaxRewindsPerPass { get; set; } = DEFAULT_MAX_REWINDS_PER_PASS;

  /// <summary>The default <see cref="MaxRepeatsWithoutNewEvents"/>.</summary>
  public const int DEFAULT_MAX_REPEATS_WITHOUT_NEW_EVENTS = 1;

  /// <summary>
  /// The convergence guard's bound (<c>...:MaxRepeatsWithoutNewEvents</c>, default
  /// <see cref="DEFAULT_MAX_REPEATS_WITHOUT_NEW_EVENTS"/>, #3133): the most times in a row a pass re-sequences a stream
  /// with no new received event since its previous re-sequence. A stream re-sequenced once settles, so one that comes back
  /// without a new received event is a stream that never settles, and each lap would rewind its perspectives again. The
  /// first repeat is allowed (a change of the stream order rule can move a settled stream once more), counted
  /// (<c>whizbang.perspective.received_stream_resequence.repeats</c>) and logged as a warning naming the stream; a stream
  /// that comes back past the bound is held: counted (<c>whizbang.perspective.received_stream_resequence.held</c>),
  /// named in a warning the first time, left in its stored order and not rewound, until a new received event reaches it.
  /// An origin position the origin-position fill gives one of its received events (a commit sequence or an origin stream
  /// version, #3250) counts as a new received event does: it is new evidence of the origin's order, and a stream whose
  /// history is given its versions a batch at a time is re-sequenced after each batch that moves it, never held for it.
  /// A local event, such as one a replay appends, does not count. Zero holds a stream the first time it comes back. At
  /// least 0. An operator's run (<see cref="IReceivedStreamResequencer"/> with no bound) is never held.
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.Guard.cs:TheDefaults_HoldAStreamThatComesBackAfterOneRepeatWithoutNewReceivedEventsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.Guard.cs:AHeldStream_IsCountedEveryPass_AndWarnedOnceWhenItIsFirstHeldAsync</tests>
  public int MaxRepeatsWithoutNewEvents { get; set; } = DEFAULT_MAX_REPEATS_WITHOUT_NEW_EVENTS;

  /// <summary>
  /// Registers the options, bound from <see cref="SECTION"/> when the host has configuration, and their validator,
  /// checked at host start. Safe to call more than once.
  /// </summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The same services.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs:TheTurnkeyPipeline_BindsTheOptionsFromConfiguration_AndValidatesThemAsync</tests>
  public static IServiceCollection AddTo(IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    services.AddOptions<ReceivedStreamResequenceOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ReceivedStreamResequenceOptions>, ReceivedStreamResequenceOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<ReceivedStreamResequenceOptions>, ReceivedStreamResequenceOptionsBinder>(
      sp => new ReceivedStreamResequenceOptionsBinder(sp.GetService<IConfiguration>())));
    return services;
  }
}

/// <summary>What the scheduled received-stream re-sequence does with the streams it finds out of order (#2994).</summary>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
public enum ReceivedStreamResequenceMode {
  /// <summary>Count and log what a cycle would store and rewind. Writes nothing.</summary>
  DryRun = 1,

  /// <summary>Store each out-of-order stream in its origins' order and declare its perspectives' rewinds, capped per pass.</summary>
  Declare = 2,
}

/// <summary>Binds <see cref="ReceivedStreamResequenceOptions"/> from configuration, when the host has any.</summary>
/// <param name="configuration">The host's configuration, or null.</param>
internal sealed class ReceivedStreamResequenceOptionsBinder(IConfiguration? configuration)
    : IConfigureOptions<ReceivedStreamResequenceOptions> {
  /// <inheritdoc />
  public void Configure(ReceivedStreamResequenceOptions options) {
    if (configuration is not null) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      configuration.GetSection(ReceivedStreamResequenceOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }
}

/// <summary>Refuses <see cref="ReceivedStreamResequenceOptions"/> whose bounds would walk nothing or spin.</summary>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.cs:TheValidator_RefusesBoundsThatWouldWalkNothingOrSpinAsync</tests>
public sealed class ReceivedStreamResequenceOptionsValidator : IValidateOptions<ReceivedStreamResequenceOptions> {
  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, ReceivedStreamResequenceOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    List<string> failures = [];
    if (options.Interval <= TimeSpan.Zero) {
      failures.Add($"{ReceivedStreamResequenceOptions.SECTION}:Interval must be positive (was {options.Interval}); "
        + "it is the pause between laps, and a pause of zero walks the store again on every cycle.");
    }
    if (options.BatchSize < 1) {
      failures.Add($"{ReceivedStreamResequenceOptions.SECTION}:BatchSize must be at least 1 (was {options.BatchSize}); "
        + "a batch below one examines no stream.");
    }
    if (options.MaxStreamsPerCycle < 1) {
      failures.Add($"{ReceivedStreamResequenceOptions.SECTION}:MaxStreamsPerCycle must be at least 1 (was {options.MaxStreamsPerCycle}); "
        + "a bound below one examines no stream.");
    }
    if (options.MaxRepeatsWithoutNewEvents < 0) {
      failures.Add($"{ReceivedStreamResequenceOptions.SECTION}:MaxRepeatsWithoutNewEvents must be at least 0 (was "
        + $"{options.MaxRepeatsWithoutNewEvents}); zero holds a stream the first time it comes back without a new received event.");
    }
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }
}
