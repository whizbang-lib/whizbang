// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2703: an answer that names event types its origin does not serve lets the receiver forget its repair-ledger rows of
/// those types under that origin: no answer from it will ever bring them, and held, they pin the origin's seal. Every
/// other origin's rows, and the origin's rows of every other type, stay.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/RedeliveryReconciliation.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-origin-answers-every-request</docs>
[Category("Messaging")]
public class RedeliveryReconcilerNotServedTests {
  private const string SAGA = "Contracts.Sagas.StepTaken, Contracts";
  private const string OWNED = "Contracts.Orders.Placed, Contracts";
  private static readonly DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

  private sealed class ForgettingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    /// <summary>The ledger's (origin, type) pairs, each with its row count.</summary>
    public Dictionary<(Guid Origin, string Type), int> Pairs { get; } = [];
    public List<(Guid Origin, string Type)> Forgotten { get; } = [];
    public Exception? Failure { get; set; }
    public int Calls { get; private set; }

    public Task<int> IntegrityForgetNonOwnerLedgerRowsAsync(
        Func<Guid, string, DateTimeOffset, bool> isNotAuthoritative, CancellationToken cancellationToken = default) {
      Calls++;
      if (Failure is not null) {
        return Task.FromException<int>(Failure);
      }
      var rows = 0;
      foreach (var ((origin, type), count) in Pairs) {
        if (isNotAuthoritative(origin, type, _now)) {
          Forgotten.Add((origin, type));
          rows += count;
        }
      }
      return Task.FromResult(rows);
    }
  }

  private sealed class CapturingLogger : ILogger {
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception), exception));
  }

  private static RedeliveryComposite _emptyAnswer(Guid origin, List<string>? notServed) => new() {
    StreamId = TrackedGuid.New().Value,
    OriginServiceId = origin,
    InnerCommitSequences = [],
    NotServedEventTypes = notServed,
  };

  private static ServiceProvider _services(ForgettingCoordinator? coordinator) {
    var services = new ServiceCollection();
    if (coordinator is not null) {
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
    }
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingATypeNotServed_ForgetsThatOriginsRowsOfItAloneAsync() {
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var coordinator = new ForgettingCoordinator();
    coordinator.Pairs[(origin, SAGA)] = 12;
    coordinator.Pairs[(origin, OWNED)] = 40;
    coordinator.Pairs[(other, SAGA)] = 3;
    await using var services = _services(coordinator);
    var logger = new CapturingLogger();

    var result = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(origin, [SAGA]), [], services, logger, _now);

    await Assert.That(result).IsEqualTo(RedeliveryReconciliation.None).Because("the answer carried no event to reconcile");
    await Assert.That(coordinator.Forgotten).IsEquivalentTo([(origin, SAGA)])
      .Because("the origin said it serves none of that type; another origin's rows of it, and its own other types, stay");
    await Assert.That(logger.Entries.Single().Level).IsEqualTo(LogLevel.Information);
    await Assert.That(logger.Entries.Single().Message).Contains("12").And.Contains(SAGA).And.Contains(origin.ToString());
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingATypeNotServed_WhoseRowsAreAlreadyGone_ReportsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new ForgettingCoordinator();
    await using var services = _services(coordinator);
    var logger = new CapturingLogger();

    _ = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(origin, [SAGA]), [], services, logger, _now);

    await Assert.That(coordinator.Calls).IsEqualTo(1);
    await Assert.That(logger.Entries).IsEmpty().Because("nothing was forgotten, so there is nothing to report");
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingNoTypeNotServed_AsksTheLedgerNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new ForgettingCoordinator();
    await using var services = _services(coordinator);

    _ = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(origin, null), [], services, new CapturingLogger(), _now);
    _ = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(origin, []), [], services, new CapturingLogger(), _now);

    await Assert.That(coordinator.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task Reconcile_AnAnswerWithoutAnOrigin_ForgetsNothingAsync() {
    var coordinator = new ForgettingCoordinator();
    coordinator.Pairs[(Guid.Empty, SAGA)] = 1;
    await using var services = _services(coordinator);

    var result = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(Guid.Empty, [SAGA]), [], services, new CapturingLogger(), _now);

    await Assert.That(result).IsEqualTo(RedeliveryReconciliation.None);
    await Assert.That(coordinator.Calls).IsEqualTo(0).Because("without an origin there is no pair to name");
  }

  [Test]
  public async Task Reconcile_AnAnswerNamingATypeNotServed_WithoutACoordinator_DoesNothingAsync() {
    await using var services = _services(null);
    var logger = new CapturingLogger();

    var result = await RedeliveryReconciler.ReconcileAsync(
      _emptyAnswer(TrackedGuid.New().Value, [SAGA]), [], services, logger, _now);

    await Assert.That(result).IsEqualTo(RedeliveryReconciliation.None);
    await Assert.That(logger.Entries).IsEmpty();
  }

  [Test]
  public async Task Reconcile_ForgettingFails_LogsWhatFailed_AndStillReconcilesAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new ForgettingCoordinator { Failure = new InvalidOperationException("ledger unavailable") };
    await using var services = _services(coordinator);
    var logger = new CapturingLogger();

    var result = await RedeliveryReconciler.ReconcileAsync(_emptyAnswer(origin, [SAGA]), [], services, logger, _now);

    await Assert.That(result).IsEqualTo(RedeliveryReconciliation.None);
    var entry = logger.Entries.Single();
    await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(entry.Message).Contains(origin.ToString()).And.Contains(SAGA);
    await Assert.That(entry.Exception!.Message).IsEqualTo("ledger unavailable");
  }

  [Test]
  public async Task Reconcile_ForgettingCanceled_PropagatesAsync() {
    var coordinator = new ForgettingCoordinator { Failure = new OperationCanceledException() };
    await using var services = _services(coordinator);

    await Assert.That(async () => await RedeliveryReconciler.ReconcileAsync(
      _emptyAnswer(TrackedGuid.New().Value, [SAGA]), [], services, new CapturingLogger(), _now))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task NotServedEventTypes_RoundTripsOnTheWire_AndIsAbsentFromAnOlderOriginsBundleAsync() {
    var options = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(RedeliveryComposite));
    var sent = _emptyAnswer(TrackedGuid.New().Value, [SAGA]);

    var json = JsonSerializer.Serialize(sent, typeInfo);
    var read = (RedeliveryComposite)JsonSerializer.Deserialize(json, typeInfo)!;
    var olderNode = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(_emptyAnswer(TrackedGuid.New().Value, null), typeInfo))!
      .AsObject();
    _ = olderNode.Remove("NotServedEventTypes");
    _ = olderNode.Remove("notServedEventTypes");
    var olderJson = olderNode.ToJsonString();
    var older = (RedeliveryComposite)JsonSerializer.Deserialize(olderJson, typeInfo)!;

    await Assert.That(read.NotServedEventTypes).IsEquivalentTo([SAGA]);
    await Assert.That(olderJson).DoesNotContain("otServedEventTypes").Because("precondition: the bundle of an origin that predates the field");
    await Assert.That(older.NotServedEventTypes).IsNull().Because("an older origin's bundle names nothing, and forgets nothing");
  }
}
