// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The events of a stream the open unit of work has emitted and not committed (#2640): those an ambient
/// <see cref="DispatchOutboxCollector"/> holds for the commit that stores them with the step that emitted them. An event
/// dispatched outside such a unit is written through the work coordinator as it is emitted, so the fold reads it from the
/// event store instead.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read#pending-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelTests.cs</tests>
internal static class PendingStreamEvents {
  /// <summary>
  /// The pending events of <paramref name="streamId"/> whose types are <paramref name="eventTypes"/>, in the order they
  /// were emitted; none when no unit of work is open.
  /// </summary>
  public static IReadOnlyList<PendingStreamEvent> Of(Guid streamId, IReadOnlyList<Type> eventTypes, IServiceProvider services) {
    if (DispatchOutboxCollector.Current is not { } collector) {
      return [];
    }
    List<PendingStreamEvent>? pending = null;
    Dictionary<string, Type>? folded = null;
    ILifecycleMessageDeserializer? deserializer = null;
    foreach (var message in collector.Collected) {
      if (!message.IsEvent || message.StreamId != streamId) {
        continue;
      }
      folded ??= EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
      if (!EventTypeMatchingHelper.TryResolveType(folded, message.MessageType, out _)) {
        continue;
      }
      deserializer ??= services.GetRequiredService<ILifecycleMessageDeserializer>();
      if (deserializer.DeserializeFromJsonElement(message.Envelope.Payload, message.MessageType) is IEvent @event) {
        (pending ??= []).Add(new PendingStreamEvent(message.MessageId, @event));
      }
    }
    return pending ?? [];
  }
}
