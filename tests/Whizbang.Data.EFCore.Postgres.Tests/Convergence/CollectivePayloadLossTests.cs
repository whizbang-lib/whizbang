// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A replay that cannot read a collective reports the loss instead of succeeding (#3031). A row's stamp names the
/// collective that reached it live, so a replay that cannot read that collective fails, naming it, and leaves the row as it
/// was. A collective stream archived whole whose archive was deleted is left out of every replay and reported, since no
/// replay can say which rows its collectives reached.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/ArchivedCollectiveStreams.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard7")]
public class CollectivePayloadLossTests {
  [Test]
  public async Task ARewindOfARowStampedByACollectiveWhoseArchiveWasDeleted_FailsNamingIt_AndTheLossIsLoggedAsync() {
    var log = new ErrorLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddSingleton<ILoggerProvider>(log));
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);
    var before = await h.RowAsync(a);

    await h.ArchiveWholeAsync(bonus.StreamId);
    await h.Archive().DeleteAsync(bonus.StreamId);
    var thrown = await Assert.That(async () => await h.RewindAsync(a, events[0])).Throws<InvalidOperationException>();

    await Assert.That(await _ledgerAsync(h, bonus.StreamId)).IsEqualTo("Archived, archive deleted")
      .Because("the control: the ledger records the deleted archive");
    await Assert.That(thrown!.Message).Contains(bonusId.ToString()).And.Contains("#3031");
    await Assert.That(await h.RowAsync(a)).IsEqualTo(before).Because("the row is left as it was rather than rebuilt without the bonus");
    await Assert.That(log.Lines.Any(l => l.Contains(bonus.StreamId.ToString(), StringComparison.Ordinal))).IsTrue()
      .Because("the deleted archive is reported by the stream it held");
  }

  [Test]
  public async Task ACollectiveAppliedBeforeStamping_WhoseArchiveWasDeleted_IsLeftOutAndReported_AndTheRewindRunsAsync() {
    var log = new ErrorLog();
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddSingleton<ILoggerProvider>(log));
    await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    var (a, events) = await h.OpenCreditedAsync(100m);
    var bonus = new StampBonus { Scope = CollectiveHarness.Scope(), Amount = 10m };
    var bonusId = await h.AppendCollectiveAsync(bonus);
    await h.FoldAsync(a, events);
    await h.ApplyAsync(bonusId);

    await h.ArchiveWholeAsync(bonus.StreamId);
    await h.Archive().DeleteAsync(bonus.StreamId);
    await h.RewindAsync(a, events[0]);

    await Assert.That(await h.StampsAsync(a)).IsEmpty().Because("the control: applied before stamping, so no stamp names it");
    await Assert.That(await _ledgerAsync(h, bonus.StreamId)).IsEqualTo("Archived, archive deleted");
    await Assert.That(await h.FieldAsync(a, "Bonus")).IsEqualTo("0")
      .Because("no replay can read it, and nothing says which rows it reached");
    await Assert.That(log.Lines.Any(l => l.Contains(bonus.StreamId.ToString(), StringComparison.Ordinal) && l.Contains("#3031", StringComparison.Ordinal)))
      .IsTrue().Because("the loss is reported, never silent");
  }

  // The ledger row of a stream: its state, whether its archive was deleted, and its type, as the replay's listing reads them.
  private static async Task<string?> _ledgerAsync(CollectiveHarness h, Guid stream) =>
    await h.ScalarAsync<string>(
      "SELECT state || CASE WHEN archive_deleted_at IS NOT NULL THEN ', archive deleted' ELSE ', locator ' || COALESCE(archive_locator, 'none') "
      + "|| ', type ' || stream_type END FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));

  /// <summary>Every line logged at Error or above.</summary>
  private sealed class ErrorLog : ILoggerProvider {
    private readonly Lock _lock = new();
    private readonly List<string> _lines = [];

    public List<string> Lines {
      get {
        lock (_lock) {
          return [.. _lines];
        }
      }
    }

    public ILogger CreateLogger(string categoryName) => new Writer(this);

    public void Dispose() { }

    private sealed class Writer(ErrorLog log) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
          Func<TState, Exception?, string> formatter) {
        if (!IsEnabled(logLevel)) {
          return;
        }
        lock (log._lock) {
          log._lines.Add(formatter(state, exception));
        }
      }
    }
  }
}
