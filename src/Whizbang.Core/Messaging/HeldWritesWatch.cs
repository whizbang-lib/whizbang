// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Measures how long a receptor handling holds its outbox writes (#2782). Since #2653 a handling is one unit of work: what
/// its body sends is held until the body returns, so a body that does long work holds every write for that whole time,
/// and nothing it sent is visible until then. At release, once per handling, the hold is recorded, and a hold longer than
/// the threshold is counted and logged as a warning that names the receptor, the handled message, the hold and the
/// number of writes, and points at the shape for long work: one handling per item, chained by events.
/// Nothing else changes: the writes are released together, or dropped together on a refusal.
/// </summary>
/// <docs>fundamentals/receptors/command-refusal#long-work-holds-its-writes</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWritesWarningTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherHeldWritesWarningTests.cs</tests>
internal sealed partial class HeldWritesWatch {
  /// <summary>The log category the warning is written under.</summary>
  internal const string LOG_CATEGORY = "Whizbang.Core.Messaging.HeldWrites";

  /// <summary>How long a handling may hold its writes before the warning, unless configured otherwise.</summary>
  internal static TimeSpan DefaultThreshold => TimeSpan.FromSeconds(5);

  /// <summary>What the warning and the metrics call a handling whose receptor was not named.</summary>
  internal const string UNNAMED_RECEPTOR = "an unnamed receptor";

  private readonly TimeProvider _time;
  private readonly TimeSpan _threshold;
  private readonly DispatcherMetrics? _metrics;
  private readonly IServiceProvider _services;

  /// <summary>Watches holds on <paramref name="time"/>, warning past <paramref name="threshold"/>.</summary>
  /// <param name="time">The clock a hold is measured on.</param>
  /// <param name="threshold">How long a hold may last before it is reported; zero or less reports none.</param>
  /// <param name="metrics">Where a hold is recorded, or null when no metrics are registered.</param>
  /// <param name="services">Where the warning's logger comes from, resolved only when one is written.</param>
  internal HeldWritesWatch(TimeProvider time, TimeSpan threshold, DispatcherMetrics? metrics, IServiceProvider services) {
    _time = time;
    _threshold = threshold;
    _metrics = metrics;
    _services = services;
  }

  /// <summary>The moment a hold starts, as <see cref="Released"/> takes it.</summary>
  /// <returns>The timestamp.</returns>
  internal long Start() => _time.GetTimestamp();

  /// <summary>
  /// Reports a hold that started at <paramref name="startedAt"/> and is released now with <paramref name="heldWrites"/>
  /// writes. A hold of no writes delayed nothing and is not reported.
  /// </summary>
  /// <param name="startedAt">What <see cref="Start"/> returned when the hold began.</param>
  /// <param name="heldWrites">How many writes are released.</param>
  /// <param name="receptorId">The receptor whose handling held them, or null when none was named.</param>
  /// <param name="messageType">The type of the message the handling handled.</param>
  /// <param name="messageId">The handled message's id, or null when the handling had none (a local invoke).</param>
  internal void Released(long startedAt, int heldWrites, string? receptorId, Type messageType, Guid? messageId) {
    if (heldWrites == 0) {
      return;
    }
    var held = _time.GetElapsedTime(startedAt);
    var receptor = receptorId ?? UNNAMED_RECEPTOR;
    var messageTypeName = TypeNameFormatter.ForLog(messageType);
    var receptorTag = new KeyValuePair<string, object?>("receptor", receptor);
    var messageTypeTag = new KeyValuePair<string, object?>("message_type", messageTypeName);
    _metrics?.HeldWritesDuration.Record(held.TotalMilliseconds, receptorTag, messageTypeTag);
    if (_threshold <= TimeSpan.Zero || held < _threshold) {
      return;
    }
    _metrics?.LongHeldWrites.Add(1, receptorTag, messageTypeTag);
    LogHeldWritesTooLong(_services.GetLoggerOrNullLogger(LOG_CATEGORY), receptor, heldWrites, held.TotalSeconds,
      messageTypeName, messageId, _threshold.TotalSeconds);
  }

  [LoggerMessage(
    EventId = 1,
    Level = LogLevel.Warning,
    Message = "Receptor {ReceptorId} held {HeldWrites} outbox writes for {HeldSeconds:F1} s while handling {MessageType} {MessageId}, " +
      "past the {ThresholdSeconds:F1} s warning threshold. A handling's writes are written only when its receptor returns, " +
      "so nothing it sent is visible until then. Do long work as one handling per item: publish an event per item and " +
      "handle each in a receptor of its own, so each item's writes commit as it finishes.")]
  private static partial void LogHeldWritesTooLong(ILogger logger, string receptorId, int heldWrites, double heldSeconds,
    string messageType, Guid? messageId, double thresholdSeconds);
}

/// <summary>
/// The receptor handling whose writes <see cref="CommandRefusal.HoldingWritesAsync{TState, TResult}"/> holds, and the watch
/// its hold is measured on (#2782).
/// </summary>
/// <param name="Watch">The watch the hold is measured on.</param>
/// <param name="ReceptorId">The receptor, or null when the body names it as it runs (generated local dispatch does).</param>
/// <param name="MessageType">The type of the handled message.</param>
/// <param name="MessageId">The handled message's id, or null when there is none (a local invoke).</param>
internal readonly record struct HeldHandling(HeldWritesWatch Watch, string? ReceptorId, Type MessageType, Guid? MessageId);
