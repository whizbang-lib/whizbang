// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// What a CryptoShred disposition reads (#2980): a protected event, the event store it is loaded from, and a key store that
/// holds, has destroyed, or cannot answer for its subject's key.
/// </summary>
internal static class CryptoShredDoubles {
  /// <summary>A protected event: its note is sealed under its subject's personal-data key.</summary>
  internal sealed record NoteTaken(Guid SubjectId, string? Note) : IEvent;

  static CryptoShredDoubles() {
    ProtectedTypes.Register(typeof(NoteTaken), static p => [((NoteTaken)p).SubjectId], ["SubjectId"],
      [new ProtectedMember("Note", DataClass.PersonalData, null, 0)]);
  }

  /// <summary>Registers the protected event type; call before a test builds its targets.</summary>
  public static string NoteType() => TypeNameFormatter.Format(typeof(NoteTaken));

  /// <summary>An event store holding the given events, read back as the truncate's loader reads them.</summary>
  internal sealed class StoredEvents(List<(Guid Id, IEvent Payload)> events) : IEventStore {
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      foreach (var (id, payload) in events.Where(e => eventTypes.Contains(e.Payload.GetType()))) {
        yield return new MessageEnvelope<IEvent> {
          MessageId = MessageId.From(id),
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
          Hops = [],
          Payload = payload,
        };
      }
    }

    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => throw new NotSupportedException();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => throw new NotSupportedException();
  }

  /// <summary>A key store holding the given keys, recording what it is asked for, or not answering.</summary>
  internal sealed class KeyStore(SubjectKeyRef[] live, bool down = false) : ISubjectKeyStore {
    public List<SubjectKeyRef> Asked { get; } = [];

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
      if (down) {
        return ValueTask.FromException<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(new TimeoutException("the key store did not answer"));
      }
      Asked.AddRange(refs);
      return ValueTask.FromResult<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>>(
        refs.Where(live.Contains).ToDictionary(r => r, _ => SubjectKey.CreateRandom()));
    }

    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
