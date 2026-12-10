// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// <c>Disposition.CryptoShred</c> for a stream's prefix (#2980): the detail is discarded, as <c>Delete</c> discards it, once
/// it holds nothing readable: every key its protected events are sealed under is destroyed. While any key is live the data
/// is kept and the truncate says so; a key store that does not answer aborts the truncate, keeping the data.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#dispositions</docs>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamPrefixTruncator.cs</code-under-test>
public class StreamPrefixTruncatorCryptoShredTests {
  private static readonly Guid _stream = new("0192f1a0-0000-7000-8000-0000000000cc");
  private static readonly Guid _subject = Guid.CreateVersion7();

  /// <summary>A protected event: its note is sealed under its subject's personal-data key.</summary>
  internal sealed record NoteTaken(Guid SubjectId, string? Note) : IEvent;

  /// <summary>An event with nothing protected.</summary>
  internal sealed record Tidied(Guid StreamId) : IEvent;

  static StreamPrefixTruncatorCryptoShredTests() {
    ProtectedTypes.Register(typeof(NoteTaken), static p => [((NoteTaken)p).SubjectId], ["SubjectId"],
      [new ProtectedMember("Note", DataClass.PersonalData, null, 0)]);
  }

  private sealed class Coordinator(params (Guid EventId, Type Type)[] range) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<(long Through, bool Archive)> Truncates { get; } = [];

    Task<IReadOnlyList<EphemeralDestructionTarget>> IWorkCoordinator.GetStreamTruncateTargetsAsync(
        Guid streamId, long throughVersion, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<EphemeralDestructionTarget>>(
        [.. range.Select(e => new EphemeralDestructionTarget(e.EventId, streamId, TypeNameFormatter.Format(e.Type)))]);

    Task<StreamTruncateResult> IWorkCoordinator.TruncateStreamPrefixAsync(
        Guid streamId, long throughVersion, bool archive, CancellationToken cancellationToken) {
      Truncates.Add((throughVersion, archive));
      return Task.FromResult(new StreamTruncateResult("truncated", range.Length));
    }

    Task<IReadOnlyList<string>> IWorkCoordinator.GetConsumingPerspectiveNamesAsync(
        Guid streamId, long throughVersion, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
  }

  private sealed class Hook : IDestructionHook {
    public ValueTask<DestructionResult> OnBeforeDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(DestructionResult.Proceed());

    public ValueTask OnAfterDestructionAsync(DestructionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  private sealed class ListLogger : ILogger<StreamPrefixTruncator> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private static (Guid Id, IEvent Payload) _note() => (TrackedGuid.New(), new NoteTaken(_subject, null));

  private static StreamPrefixTruncator _truncator(Coordinator coordinator, IEnumerable<(Guid Id, IEvent Payload)> stored,
      ISubjectKeyStore? keys, ListLogger? logger = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IEventStore>(new StoredEvents([.. stored]));
    if (keys is not null) {
      services.AddSingleton(keys);
    }
    return new StreamPrefixTruncator(coordinator, (ILogger<StreamPrefixTruncator>?)logger ?? NullLogger<StreamPrefixTruncator>.Instance,
      new Hook(), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), null);
  }

  [Test]
  public async Task WhileAKeyOfTheRangeIsLive_TheDataIsKept_AndTheTruncateSaysWhyAsync() {
    var note = _note();
    var keys = new KeyStore(live: [new SubjectKeyRef(_subject, DataClass.PersonalData)]);
    var coordinator = new Coordinator((note.Id, typeof(NoteTaken)));
    var logger = new ListLogger();

    var result = await _truncator(coordinator, [note], keys, logger).TruncateAsync(_stream, 4, Disposition.CryptoShred);

    await Assert.That(result).IsEqualTo(new StreamTruncateResult(StreamTruncateStatus.CRYPTO_SHRED_KEYS_LIVE, 0));
    await Assert.That(coordinator.Truncates).IsEmpty();
    await Assert.That(keys.Asked).IsEquivalentTo([new SubjectKeyRef(_subject, DataClass.PersonalData)]);
    await Assert.That(logger.Entries.Exists(e => e.Level == LogLevel.Information && e.Message.Contains("CryptoShred", StringComparison.Ordinal)
      && e.Message.Contains(_stream.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task OnceEveryKeyOfTheRangeIsDestroyed_TheDetailIsDiscardedAsADeleteDiscardsItAsync() {
    var note = _note();
    var tidied = ((Guid)TrackedGuid.New(), (IEvent)new Tidied(_stream));
    var coordinator = new Coordinator((note.Id, typeof(NoteTaken)), (tidied.Item1, typeof(Tidied)));

    var result = await _truncator(coordinator, [note, tidied], new KeyStore(live: []))
      .TruncateAsync(_stream, 4, Disposition.CryptoShred);

    await Assert.That(result.Status).IsEqualTo("truncated");
    await Assert.That(coordinator.Truncates).IsEquivalentTo([(4L, false)]);
  }

  [Test]
  public async Task ARangeWithNothingProtected_IsDiscarded_WithoutAskingTheKeyStoreAsync() {
    var tidied = ((Guid)TrackedGuid.New(), (IEvent)new Tidied(_stream));
    var coordinator = new Coordinator((tidied.Item1, typeof(Tidied)));
    var keys = new KeyStore(live: []);

    var result = await _truncator(coordinator, [tidied], keys).TruncateAsync(_stream, 2, Disposition.CryptoShred);

    await Assert.That(result.Status).IsEqualTo("truncated");
    await Assert.That(keys.Asked).IsEmpty();
  }

  [Test]
  public async Task AProtectedRange_WithNoKeyStoreRegistered_IsKeptAsync() {
    var note = _note();
    var coordinator = new Coordinator((note.Id, typeof(NoteTaken)));

    var result = await _truncator(coordinator, [note], keys: null).TruncateAsync(_stream, 4, Disposition.CryptoShred);

    await Assert.That(result.Status).IsEqualTo(StreamTruncateStatus.CRYPTO_SHRED_KEYS_LIVE);
    await Assert.That(coordinator.Truncates).IsEmpty();
  }

  [Test]
  public async Task AKeyStoreThatDoesNotAnswer_AbortsTheTruncate_KeepingTheDataAsync() {
    var note = _note();
    var coordinator = new Coordinator((note.Id, typeof(NoteTaken)));

    await Assert.That(async () => await _truncator(coordinator, [note], new KeyStore(live: [], down: true))
      .TruncateAsync(_stream, 4, Disposition.CryptoShred)).Throws<TimeoutException>();

    await Assert.That(coordinator.Truncates).IsEmpty().Because("unavailable is not erased");
  }

  /// <summary>An event store holding the given events, read back as the truncate's loader reads them.</summary>
  private sealed class StoredEvents(List<(Guid Id, IEvent Payload)> events) : IEventStore {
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
  private sealed class KeyStore(SubjectKeyRef[] live, bool down = false) : ISubjectKeyStore {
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
