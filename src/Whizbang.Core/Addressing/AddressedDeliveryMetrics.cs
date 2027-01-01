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

  /// <summary>The tag naming what became of a received handshake message (one of the <c>OUTCOME_</c> values).</summary>
  public const string OUTCOME_TAG = "outcome";

  /// <summary>The tag naming a handshake message's kind: <c>hello</c>, <c>here</c>, <c>keep_set</c>, <c>retired</c> or
  /// <c>retirement_applied</c>.</summary>
  public const string KIND_TAG = "kind";

  /// <summary>A message this service answered or applied.</summary>
  public const string OUTCOME_HANDLED = "handled";

  /// <summary>This service's own broadcast, come back on its own subscription.</summary>
  public const string OUTCOME_OWN = "own";

  /// <summary>A message for another service (the emulator and RabbitMQ deliver every message to every subscription).</summary>
  public const string OUTCOME_NOT_ADDRESSED = "not_addressed";

  /// <summary>A message whose protocol range does not overlap this release's.</summary>
  public const string OUTCOME_INCOMPATIBLE = "incompatible";

  /// <summary>A message that does not read as a handshake message this release knows.</summary>
  public const string OUTCOME_UNREADABLE = "unreadable";
#pragma warning restore CA1707

  private static readonly AddressedStampReason[] _reasons = Enum.GetValues<AddressedStampReason>();
  private static readonly string[] _kinds = ["hello", "here", "keep_set", "retired", "retirement_applied"];
  private static readonly string[] _outcomes = [OUTCOME_HANDLED, OUTCOME_OWN, OUTCOME_NOT_ADDRESSED, OUTCOME_INCOMPATIBLE, OUTCOME_UNREADABLE];
  private readonly long[] _stamped = new long[_reasons.Length];
  private readonly long[] _sent = new long[_kinds.Length];
  private readonly long[] _received = new long[_outcomes.Length];
  private long _drift;
  private Func<(int Entries, ConsumerDirectoryState State)> _directory = static () => (0, ConsumerDirectoryState.Cold);

  /// <summary>Creates the instruments.</summary>
  /// <param name="meterFactory">The meter factory.</param>
  public AddressedDeliveryMetrics(IMeterFactory meterFactory) {
    ArgumentNullException.ThrowIfNull(meterFactory);
    var meter = meterFactory.Create(METER_NAME);
    // The publish path counts into a fixed slot per reason (no tag set built per message); the instrument reads them.
    _ = meter.CreateObservableCounter("whizbang.addressed.stamped", _observeStamped, unit: "{message}",
      description: "Messages stamped on publish, tagged by reason: addressed (recipients from a settled directory) or why it was broadcast");
    _ = meter.CreateObservableCounter("whizbang.addressed.handshake.sent", () => _observe(_sent, _kinds, KIND_TAG), unit: "{message}",
      description: "Handshake messages this instance sent, tagged by kind");
    _ = meter.CreateObservableCounter("whizbang.addressed.handshake.received", () => _observe(_received, _outcomes, OUTCOME_TAG), unit: "{message}",
      description: "Handshake messages this instance received, tagged by outcome");
    _ = meter.CreateObservableCounter("whizbang.addressed.drift_detected", () => Interlocked.Read(ref _drift), unit: "{exchange}",
      description: "Exchanges redone because a peer's checkpoint carried a keep-set hash this service does not hold");
    EntriesRetired = meter.CreatePassiveCounter<long>("whizbang.addressed.entries_retired", unit: "{entry}",
      description: "Consumer-directory entries retired, here or at another service's request");
    _ = meter.CreateObservableGauge("whizbang.addressed.directory_entries", () => _directory().Entries, unit: "{entry}",
      description: "Services in this service's consumer directory");
    _ = meter.CreateObservableGauge("whizbang.addressed.directory_settled", () => _directory().State == ConsumerDirectoryState.Settled ? 1 : 0,
      description: "1 when the directory is settled and publishes are addressed, 0 when they are broadcast");
  }

  /// <summary>Exchanges the drift net redid so far.</summary>
  public long DriftDetectedCount => Interlocked.Read(ref _drift);

  /// <summary>Entries retired.</summary>
  public PassiveCounter<long> EntriesRetired { get; }

  /// <summary>The tag value for a stamp reason, snake case.</summary>
  /// <param name="reason">The reason.</param>
  /// <returns>The tag value.</returns>
  public static string ReasonTag(AddressedStampReason reason) => reason switch {
    AddressedStampReason.Addressed => "addressed",
    AddressedStampReason.Cold => "cold",
    AddressedStampReason.WarmingUp => "warming_up",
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

  /// <summary>The kind tag of a handshake message.</summary>
  /// <param name="message">The message.</param>
  /// <returns>The tag value.</returns>
  public static string KindOf(IAddressedDeliveryMessage message) => message switch {
    AddressedDeliveryHello => _kinds[0],
    AddressedDeliveryHere => _kinds[1],
    AddressedDeliveryKeepSet => _kinds[2],
    AddressedDeliveryRetired => _kinds[3],
    _ => _kinds[4],
  };

  /// <summary>Counts one sent handshake message.</summary>
  /// <param name="message">The message.</param>
  public void CountSent(IAddressedDeliveryMessage message) => Interlocked.Increment(ref _sent[Array.IndexOf(_kinds, KindOf(message))]);

  /// <summary>Counts one received handshake message.</summary>
  /// <param name="outcome">One of the <c>OUTCOME_</c> values.</param>
  public void CountReceived(string outcome) => Interlocked.Increment(ref _received[Array.IndexOf(_outcomes, outcome)]);

  /// <summary>Received handshake messages with <paramref name="outcome"/> so far.</summary>
  /// <param name="outcome">One of the <c>OUTCOME_</c> values.</param>
  /// <returns>The count.</returns>
  public long ReceivedCount(string outcome) => Interlocked.Read(ref _received[Array.IndexOf(_outcomes, outcome)]);

  /// <summary>Counts one exchange the drift net redid.</summary>
  public void CountDrift() => Interlocked.Increment(ref _drift);

  private static IEnumerable<Measurement<long>> _observe(long[] counts, string[] tags, string tag) {
    for (var i = 0; i < tags.Length; i++) {
      yield return new Measurement<long>(Interlocked.Read(ref counts[i]), new KeyValuePair<string, object?>(tag, tags[i]));
    }
  }

  private IEnumerable<Measurement<long>> _observeStamped() {
    foreach (var reason in _reasons) {
      yield return new Measurement<long>(StampedCount(reason), new KeyValuePair<string, object?>(REASON_TAG, ReasonTag(reason)));
    }
  }

  internal void Observe(Func<(int Entries, ConsumerDirectoryState State)> directory) => _directory = directory;
}
