// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Central;

/// <summary>
/// Key access counted per calling service (#2852): metrics, not a row per call. A key request is counted with its caller,
/// operation and outcome; the keys it served, with its caller and operation; a token exchange, with its outcome. Recorded
/// only when the host registers metering (<see cref="IMeterFactory"/>).
/// </summary>
internal sealed class CentralMetrics {
  /// <summary>The meter's name.</summary>
  internal const string METER_NAME = "Whizbang.Central";

  private readonly Counter<long>? _requests;
  private readonly Counter<long>? _keys;
  private readonly Counter<long>? _tokens;

  internal CentralMetrics(IMeterFactory? meterFactory) {
    if (meterFactory is null) {
      return;
    }
    var meter = meterFactory.Create(new MeterOptions(METER_NAME));
    _requests = meter.CreateCounter<long>("whizbang.central.key_requests", description: "Key requests, by calling service, operation and outcome.");
    _keys = meter.CreateCounter<long>("whizbang.central.keys_served", description: "Keys returned or destroyed, by calling service and operation.");
    _tokens = meter.CreateCounter<long>("whizbang.central.token_exchanges", description: "Token exchanges, by outcome.");
  }

  internal void Request(string caller, string operation, string outcome, int keys = 0) {
    _requests?.Add(1, new("caller", caller), new("operation", operation), new("outcome", outcome));
    if (keys > 0) {
      _keys?.Add(keys, new("caller", caller), new("operation", operation));
    }
  }

  internal void Token(string outcome) => _tokens?.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
