// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Configuration;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Decides, on receive, whether an order-critical event waits for its stream's previous published event and for how long
/// (#1627). The producer names the predecessor on an event of <see cref="SequenceIntegrity.UntilStamped"/>; the event
/// waits only when this service consumes the predecessor's type (<see cref="IConsumerRegistry"/>), since a predecessor it
/// does not consume never arrives here. It waits at most the event type's own gap wait
/// (<c>[SequenceIntegrity(GapWaitMilliseconds = ...)]</c>, from the generated catalog), else
/// <see cref="WhizbangCoreOptions.SequenceGapWait"/>.
/// </summary>
/// <remarks>
/// The catalog is indexed once at construction, so a decision is a consumer-registry probe and a dictionary probe. No
/// reflection is involved. A missing predecessor (the normal flow, or an older producer that sends none) waits for
/// nothing.
/// </remarks>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SequenceGapWaitPolicyTests.cs</tests>
public sealed class SequenceGapWaitPolicy {
  private readonly WhizbangCoreOptions _options;
  private readonly IConsumerRegistry? _consumers;
  private readonly Dictionary<string, int> _byClrName = new(StringComparer.Ordinal);

  /// <summary>Indexes every catalog entry that names its own gap wait.</summary>
  /// <param name="options">The configured gap wait.</param>
  /// <param name="catalog">The generated catalog, carrying each type's gap wait.</param>
  /// <param name="consumers">What this service consumes; without it, nothing says a predecessor will arrive here, so no
  /// event waits.</param>
  public SequenceGapWaitPolicy(WhizbangCoreOptions options, IMessageTypeCatalog catalog, IConsumerRegistry? consumers) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(catalog);
    _options = options;
    _consumers = consumers;
    foreach (var entry in catalog.GetAll()) {
      if (entry.SequenceGapWaitMilliseconds > 0) {
        _byClrName[entry.ClrTypeName] = entry.SequenceGapWaitMilliseconds;
      }
    }
  }

  /// <summary>Builds an instance from what the container holds, with the framework defaults for anything it lacks.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The policy.</returns>
  public static SequenceGapWaitPolicy Create(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new SequenceGapWaitPolicy(
      services.GetService<WhizbangCoreOptions>() ?? new WhizbangCoreOptions(),
      services.GetService<IMessageTypeCatalog>() ?? NullMessageTypeCatalog.Instance,
      services.GetService<IConsumerRegistry>());
  }

  /// <summary>How long a received event waits for the predecessor its producer named, or null when it waits for none.</summary>
  /// <param name="messageType">The received event's type, in the wire form.</param>
  /// <param name="predecessorCommitSequence">The predecessor's commit sequence at the event's origin, as the wire carries it.</param>
  /// <param name="predecessorType">The predecessor's type, in the wire form, as the wire carries it.</param>
  /// <returns>The longest wait in milliseconds, rounded up; null when there is no predecessor, this service does not
  /// consume its type, or the gap wait is off.</returns>
  public int? WaitMilliseconds(string messageType, long? predecessorCommitSequence, string? predecessorType) {
    ArgumentNullException.ThrowIfNull(messageType);
    if (predecessorCommitSequence is not > 0 || string.IsNullOrWhiteSpace(predecessorType)
        || _consumers?.HasAnyConsumer(predecessorType) != true) {
      return null;
    }
    if (EventFlagsDeriver.ToClrTypeName(messageType) is { } clrName && _byClrName.TryGetValue(clrName, out var own)) {
      return own;
    }
    var configured = _options.SequenceGapWait;
    return configured > TimeSpan.Zero ? (int)Math.Min(Math.Ceiling(configured.TotalMilliseconds), int.MaxValue) : null;
  }
}
