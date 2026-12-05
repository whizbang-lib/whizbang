// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Addressed delivery's instruments (#2847), on the <see cref="METER_NAME"/> meter. Every counter series exists at zero
/// from construction, so a dashboard can tell "none yet" from "not reporting".
/// </summary>
/// <docs>messaging/addressed-delivery#metrics</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryMetricsTests.cs</tests>
public sealed class AddressedDeliveryMetrics {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The meter's name.</summary>
  public const string METER_NAME = "Whizbang.AddressedDelivery";

  /// <summary>The tag naming why a message was stamped the way it was (an <see cref="AddressedStampReason"/>, snake case).</summary>
  public const string REASON_TAG = "reason";

  /// <summary>The tag naming what became of a heard advertisement: <c>applied</c> or <c>stale</c>.</summary>
  public const string OUTCOME_TAG = "outcome";
#pragma warning restore CA1707

  private static readonly AddressedStampReason[] _reasons = Enum.GetValues<AddressedStampReason>();
  private readonly long[] _stamped = new long[_reasons.Length];
  private Func<(int Entries, ConsumerDirectoryState State)> _directory = static () => (0, ConsumerDirectoryState.Cold);

  /// <summary>Creates the instruments.</summary>
  /// <param name="meterFactory">The meter factory.</param>
  public AddressedDeliveryMetrics(IMeterFactory meterFactory) {
    ArgumentNullException.ThrowIfNull(meterFactory);
    var meter = meterFactory.Create(METER_NAME);
    // The publish path counts into a fixed slot per reason (no tag set built per message); the instrument reads them.
    _ = meter.CreateObservableCounter("whizbang.addressed.stamped", _observeStamped, unit: "{message}",
      description: "Messages stamped on publish, tagged by reason: addressed (recipients from a settled directory) or why it was broadcast");
    AdvertisementsPublished = meter.CreatePassiveCounter<long>("whizbang.addressed.advertisements_published", unit: "{message}",
      description: "Consumer-directory advertisements this instance published for its service");
    AdvertisementsReceived = meter.CreatePassiveCounter<long>("whizbang.addressed.advertisements_received", unit: "{message}",
      description: "Consumer-directory advertisements received, tagged applied (a newer generation) or stale");
    AdvertisementsReceived.Touch(new KeyValuePair<string, object?>(OUTCOME_TAG, "applied"));
    AdvertisementsReceived.Touch(new KeyValuePair<string, object?>(OUTCOME_TAG, "stale"));
    EntriesRetired = meter.CreatePassiveCounter<long>("whizbang.addressed.entries_retired", unit: "{entry}",
      description: "Consumer-directory entries retired, by an operator or by automatic retirement");
    _ = meter.CreateObservableGauge("whizbang.addressed.directory_entries", () => _directory().Entries, unit: "{entry}",
      description: "Services in this service's consumer directory");
    _ = meter.CreateObservableGauge("whizbang.addressed.directory_settled", () => _directory().State == ConsumerDirectoryState.Settled ? 1 : 0,
      description: "1 when the directory is settled and publishes are addressed, 0 when they are broadcast");
  }

  /// <summary>Advertisements published.</summary>
  public PassiveCounter<long> AdvertisementsPublished { get; }

  /// <summary>Advertisements received, by outcome.</summary>
  public PassiveCounter<long> AdvertisementsReceived { get; }

  /// <summary>Entries retired.</summary>
  public PassiveCounter<long> EntriesRetired { get; }

  /// <summary>The tag value for a stamp reason, snake case.</summary>
  /// <param name="reason">The reason.</param>
  /// <returns>The tag value.</returns>
  public static string ReasonTag(AddressedStampReason reason) => reason switch {
    AddressedStampReason.Addressed => "addressed",
    AddressedStampReason.Cold => "cold",
    AddressedStampReason.WarmingUp => "warming_up",
    AddressedStampReason.Stalled => "stalled",
    AddressedStampReason.Framework => "framework",
    AddressedStampReason.UnknownType => "unknown_type",
    _ => "disabled",
  };

  /// <summary>Counts one stamped message: one interlocked increment, no allocation.</summary>
  /// <param name="reason">Why it was stamped as it was.</param>
  public void CountStamped(AddressedStampReason reason) => Interlocked.Increment(ref _stamped[(int)reason]);

  /// <summary>Messages stamped for <paramref name="reason"/> so far.</summary>
  /// <param name="reason">The reason.</param>
  /// <returns>The count.</returns>
  public long StampedCount(AddressedStampReason reason) => Interlocked.Read(ref _stamped[(int)reason]);

  private IEnumerable<Measurement<long>> _observeStamped() {
    foreach (var reason in _reasons) {
      yield return new Measurement<long>(StampedCount(reason), new KeyValuePair<string, object?>(REASON_TAG, ReasonTag(reason)));
    }
  }

  internal void Observe(Func<(int Entries, ConsumerDirectoryState State)> directory) => _directory = directory;
}
