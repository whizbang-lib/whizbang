// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2949: the notice recovery raises when it settles an outbox dead letter whose message id is not a UUIDv7, read back
/// into the dead letter and the id, and written as one line. Any other notice, a malformed one, or no logger writes
/// nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/UnrecoverableMessageIdNotices.cs</code-under-test>
/// <docs>operations/dead-letter-queue/recovery</docs>
public class UnrecoverableMessageIdNoticesTests {
  private static readonly Guid _deadLetter = Guid.Parse("0199f0a1-0000-7000-8000-000000000001");
  private static readonly Guid _message = Guid.Parse("09791581-ce5f-a955-3f17-6743df82231d");

  private static string _notice() => $"{UnrecoverableMessageIdNotices.PREFIX}{_deadLetter} {_message}";

  [Test]
  public async Task TryRead_TheNotice_NamesTheDeadLetterAndTheMessageAsync() {
    var read = UnrecoverableMessageIdNotices.TryRead(_notice(), out var deadLetter, out var message);

    await Assert.That(read).IsTrue();
    await Assert.That(deadLetter).IsEqualTo(_deadLetter);
    await Assert.That(message).IsEqualTo(_message);
  }

  [Test]
  [Arguments(null)]
  [Arguments("whizbang.has_more=true")]
  [Arguments("whizbang.dead_letter_unrecoverable_id 0199f0a1-0000-7000-8000-000000000001")]
  [Arguments("whizbang.dead_letter_unrecoverable_id 0199f0a1-0000-7000-8000-00000000000Z 09791581-ce5f-a955-3f17-6743df82231d")]
  [Arguments("whizbang.dead_letter_unrecoverable_id 0199f0a1-0000-7000-8000-000000000001 09791581-ce5f-a955-3f17-6743df82231Z")]
  public async Task TryRead_AnyOtherOrMalformedNotice_ReadsNothingAsync(string? text) {
    var read = UnrecoverableMessageIdNotices.TryRead(text, out var deadLetter, out var message);

    await Assert.That(read).IsFalse();
    await Assert.That(deadLetter).IsEqualTo(Guid.Empty);
    await Assert.That(message).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task Observe_TheNotice_WritesOneWarningNamingBothIdsAsync() {
    var logger = new Lines();

    UnrecoverableMessageIdNotices.Observe(_notice(), logger);
    UnrecoverableMessageIdNotices.Observe("whizbang.has_more=true", logger);
    UnrecoverableMessageIdNotices.Observe(_notice(), null);

    await Assert.That(logger.Written).Count().IsEqualTo(1);
    await Assert.That(logger.Written[0]).Contains(_deadLetter.ToString());
    await Assert.That(logger.Written[0]).Contains(_message.ToString());
  }

  [Test]
  public async Task Watch_RefusesANullConnectionAsync() {
    await Assert.That(() => UnrecoverableMessageIdNotices.Watch(null!, null)).Throws<ArgumentNullException>();
  }

  private sealed class Lines : ILogger {
    public List<string> Written { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        Written.Add(formatter(state, exception));
      }
    }
  }
}
