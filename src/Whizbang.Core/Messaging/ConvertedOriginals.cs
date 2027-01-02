// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// What each converted message was before, for the handlers of the original type that its converter keeps (#2837). Held
/// beside the message, so every stage that handles it finds them, and released with it.
/// </summary>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ConvertedMessageHandlingTests.cs</tests>
internal static class ConvertedOriginals {
  private static readonly ConditionalWeakTable<object, IReadOnlyList<ConvertedOriginal>> _originals = [];
  private static volatile bool _any;

  /// <summary>Records what <paramref name="converted"/> was, the first version first.</summary>
  /// <param name="converted">The message as its handlers get it.</param>
  /// <param name="originals">Each earlier form, with the converter's word on its handlers.</param>
  internal static void Record(object converted, IReadOnlyList<ConvertedOriginal> originals) {
    _originals.AddOrUpdate(converted, originals);
    _any = true;
  }

  /// <summary>
  /// The version of <paramref name="payload"/>, given the one its envelope says: a converted payload is this build's own, and
  /// no longer what was sent (#3372).
  /// </summary>
  /// <param name="payload">The payload an envelope is given.</param>
  /// <param name="written">The version the envelope says it was written as, or null.</param>
  internal static MessageContractStamp? ContractOf(object payload, MessageContractStamp? written) =>
    _any && _originals.TryGetValue(payload, out _) ? MessageContracts.Registered.StampOf(payload.GetType()) : written;

  /// <summary>
  /// <paramref name="receptors"/>, and the handlers its converters kept, each given the message as it was. They join the
  /// one list, so a stage's claim, its repair and replay rules and its interceptors apply to all of them once. A process
  /// that converted nothing reads one field.
  /// </summary>
  /// <param name="message">The message being handled.</param>
  /// <param name="receptors">The handlers of its own type.</param>
  /// <param name="registry">The registry the originals' handlers are found in.</param>
  /// <param name="stage">The stage being run.</param>
  internal static IReadOnlyList<ReceptorInfo> WithKept(
      object message, IReadOnlyList<ReceptorInfo> receptors, IReceptorRegistry registry, LifecycleStage stage) {
    if (!_any || !_originals.TryGetValue(message, out var originals)) {
      return receptors;
    }
    var all = new List<ReceptorInfo>(receptors);
    foreach (var original in originals) {
      foreach (var receptor in registry.GetReceptorsFor(original.Message.GetType(), stage)
          .Where(r => (r.ReceptorType ?? r.RuntimeInstance?.GetType()) is { } type && original.AlsoDeliverOriginalTo(type))) {
        all.Add(_given(original, receptor, all));
      }
    }
    return all;
  }

  /// <summary>
  /// Whether a handler its converters kept of what the message was runs at the stage. A worker that skips a stage nothing
  /// handles asks this beside the message's own type: a handler registered at startup is in no compile-time list.
  /// </summary>
  /// <param name="message">The message being handled, or null.</param>
  /// <param name="registry">The registry the originals' handlers are found in.</param>
  /// <param name="stage">The stage.</param>
  internal static bool HasKept(object? message, IReceptorRegistry registry, LifecycleStage stage) =>
    _any && message is not null && WithKept(message, [], registry, stage).Count > 0;

  private static ReceptorInfo _given(ConvertedOriginal original, ReceptorInfo receptor, List<ReceptorInfo> others) {
    var invoke = receptor.InvokeAsync;
    return receptor with {
      // A class that handles both types runs once for each, which its one id would make a second run of the same handler.
      ReceptorId = others.Exists(o => string.Equals(o.ReceptorId, receptor.ReceptorId, StringComparison.Ordinal))
        ? $"{receptor.ReceptorId} ({TypeNameFormatter.Format(original.Message.GetType())})"
        : receptor.ReceptorId,
      InvokeAsync = (services, _, envelope, caller, ct) => invoke(services, original.Message, _asOriginal(envelope, original), caller, ct),
    };
  }

  // The same message in every way but its payload, and the version that payload was written as.
  private static MessageEnvelope<object> _asOriginal(IMessageEnvelope envelope, ConvertedOriginal original) => new() {
    MessageId = envelope.MessageId,
    Payload = original.Message,
    Contract = original.Contract,
    Hops = envelope.Hops,
    DispatchContext = envelope.DispatchContext,
    Priority = envelope.Priority,
    Version = envelope.Version,
    SourceServiceId = envelope.SourceServiceId,
    SourceCommitSequence = envelope.SourceCommitSequence,
    SourceStreamVersion = envelope.SourceStreamVersion,
    DerivationFingerprint = envelope.DerivationFingerprint,
    CausedByServiceId = envelope.CausedByServiceId,
    CausedByCommitSequence = envelope.CausedByCommitSequence,
  };
}

/// <summary>An earlier form of a converted message.</summary>
/// <param name="Message">The message as it was.</param>
/// <param name="Contract">The version it was written as, or null when that isn't known.</param>
/// <param name="AlsoDeliverOriginalTo">Whether a handler of it still runs.</param>
internal readonly record struct ConvertedOriginal(object Message, MessageContractStamp? Contract, Func<Type, bool> AlsoDeliverOriginalTo);
