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
/// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/StreamModelComponentTests.cs</tests>
internal static class PendingStreamEvents {
  /// <summary>
  /// The pending events of <paramref name="streamId"/> whose types are <paramref name="eventTypes"/>, in the order they
  /// were emitted; none when no unit of work is open. A nested unit (a receptor invoked locally from inside another)
  /// holds its own writes while every unit around it still holds theirs, so the events come from the whole chain of
  /// holding collectors, outermost first: what the outer units emitted was emitted before the nested one began.
  /// </summary>
  public static IReadOnlyList<PendingStreamEvent> Of(Guid streamId, IReadOnlyList<Type> eventTypes, IServiceProvider services) {
    if (DispatchOutboxCollector.Current is not { } innermost) {
      return [];
    }
    var reader = new Reader(streamId, eventTypes, services);
    reader.Read(innermost);
    return reader.Pending ?? [];
  }

  /// <summary>Reads a chain of holding collectors, building its lookups only once a message needs them.</summary>
  private sealed class Reader(Guid streamId, IReadOnlyList<Type> eventTypes, IServiceProvider services) {
    private Dictionary<string, Type>? _folded;
    private ILifecycleMessageDeserializer? _deserializer;

    public List<PendingStreamEvent>? Pending { get; private set; }

    /// <summary>Reads <paramref name="collector"/> after every collector it is nested in.</summary>
    public void Read(DispatchOutboxCollector collector) {
      if (collector.OpenOuter is { } outer) {
        Read(outer);
      }
      foreach (var message in collector.Collected) {
        if (!message.IsEvent || message.StreamId != streamId) {
          continue;
        }
        _folded ??= EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
        if (!EventTypeMatchingHelper.TryResolveType(_folded, message.MessageType, out _)) {
          continue;
        }
        _deserializer ??= services.GetRequiredService<ILifecycleMessageDeserializer>();
        if (_deserializer.DeserializeFromJsonElement(message.Envelope.Payload, message.MessageType) is IEvent @event) {
          // #2674: with the scope it was emitted under, which a scoped read folds into the scope the row would take
          (Pending ??= []).Add(new PendingStreamEvent(message.MessageId, @event) { Scope = message.Scope });
        }
      }
    }
  }
}
