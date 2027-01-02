// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Observability.Tests;

/// <summary>
/// #3375: a service that has learned as many names as it takes says so in its log, once, and still keeps what it learned.
/// </summary>
/// <remarks>
/// The names a process learns are one table for the whole process, and nothing empties it. Filling it where other tests learn
/// names would refuse theirs, so this test is in a project where nothing else learns one, and is the only test that does.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/LearnedNameKeeper.cs</code-under-test>
[NotInParallel("LearnedNamesLimit")]
public class LearnedNameLimitWarningTests {
  private const string KEY = "learned-name-limit/probe";

  private sealed class Probe;

  private static string _name(int number) => $"Elsewhere.Flood.Renamed{number}, Elsewhere.Contracts";

  [Test]
  public async Task TheLimitOfLearnedNames_IsSaidOnceInTheLog_AndWhatWasLearnedIsStillKeptAsync() {
    MessageContracts.Registered.Register(typeof(Probe), 1, KEY);
    var contract = new MessageContractStamp { Key = KEY, Version = 1 };
    var keeper = new LearnedNameKeeper();
    var store = new KeepingCoordinator();
    var log = new CapturingLogger();

    await Assert.That(LearnedMessageNames.Registered.Learn(_name(0), contract)).IsTrue();
    await keeper.KeepAsync([_received(_name(0))], store, log, CancellationToken.None);
    await Assert.That(log.Entries).IsEmpty().Because("there is room for more names yet");

    for (var number = 1; number < LearnedMessageNames.LIMIT; number++) {
      _ = LearnedMessageNames.Registered.Learn(_name(number), contract);
    }
    await Assert.That(LearnedMessageNames.Registered.Learn(_name(LearnedMessageNames.LIMIT), contract)).IsFalse().Because("the limit is reached");

    await keeper.KeepAsync([_received(_name(1))], store, log, CancellationToken.None);
    await keeper.KeepAsync([_received(_name(2))], store, log, CancellationToken.None);

    await Assert.That(log.Entries.Count).IsEqualTo(1).Because("it is said once, by the first worker to store a message after");
    await Assert.That(log.Entries[0].Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(log.Entries[0].Message).StartsWith("This service has learned 1000 names other services gave its messages, and takes no more");
    await Assert.That(store.Kept.Select(static kept => kept.Name)).IsEquivalentTo([_name(0), _name(1), _name(2)])
      .Because("what was learned before the limit is kept as ever");
  }

  private static InboxMessage _received(string messageType) {
    var id = MessageId.New();
    return new InboxMessage {
      MessageId = id.Value,
      HandlerName = "LearnedNameLimitWarningTests",
      MessageType = messageType,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = id,
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
      },
      EnvelopeType = EnvelopeTypeNameHelper.Format(messageType),
    };
  }

  private sealed class CapturingLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  // Keeps the names it is given, and implements nothing else a coordinator has a default for.
  private sealed class KeepingCoordinator : IWorkCoordinator {
    public List<LearnedMessageName> Kept { get; } = [];

    public Task KeepLearnedMessageNamesAsync(IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken = default) {
      Kept.AddRange(names);
      return Task.CompletedTask;
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
