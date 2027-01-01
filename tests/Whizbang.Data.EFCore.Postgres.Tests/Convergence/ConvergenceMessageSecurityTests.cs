// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Exceptions;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Message security on (#3169, #3162): receivers that refuse anonymous messages (<c>AllowAnonymous = false</c>, the
/// framework's message security context provider registered). A representative set of pairs runs to its fixed point, and
/// every message the engine sent toward a receiver (manifest asks and answers, checkpoints, position asks and answers,
/// repair requests, redelivery bundles, and the reports the integrity workers publish) passes the receiver's gate: none is
/// refused, so none is retried to its attempt limit and dead-lettered. The pairs reach no saga: the convergence harness
/// hosts none, so a saga's reclaim, tick or deadline (#3162) is not in this traffic.
/// </summary>
/// <docs>fundamentals/security/message-security#default-provider</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceMessageSecurityTests : EFCoreTestBase {
  /// <summary>Pairs that between them send every kind of integrity traffic: repair, position fill, placement, re-answer.</summary>
  public static IEnumerable<Func<string>> Pairs() => new[] {
    "era:" + nameof(IntegrityEra.ReceivedWithoutOriginPosition),
    "era:" + nameof(IntegrityEra.LegacyCompositeChildIds),
    "scenario:purged-before-positions-kept",
    "scenario:seal-re-answer-at-a-lowered-bulk-threshold",
  }.Select(p => (Func<string>)(() => p));

  [Test]
  [MethodDataSource(nameof(Pairs))]
  public async Task WithAnonymousMessagesRefused_NoMessageTheEngineSends_IsRefusedByItsReceiverAsync(string shape) {
    var (kind, name) = (shape[..shape.IndexOf(':')], shape[(shape.IndexOf(':') + 1)..]);
    await using var pair = kind == "era"
      ? await IntegrityEraFixtureTests.EraShapeAsync(Enum.Parse<IntegrityEra>(name), ConnectionString, DbContextOptions)
      : await ConvergenceScenarios.All.Single(s => s.Name == name).BuildAsync(ConnectionString, DbContextOptions);
    var result = await ConvergenceRunner.RunAsync(pair);
    await using var receiver = new ServiceCollection()
      .AddLogging()
      .AddWhizbangMessageSecurity(o => o.AllowAnonymous = false)
      .BuildServiceProvider();

    var traffic = pair.Harness.WireTraffic();
    var refused = new List<string>();
    var unresolved = new List<string>();
    foreach (var (from, envelope) in traffic) {
      if (envelope.Payload is System.Text.Json.JsonElement) {
        unresolved.Add($"{from}: {envelope.MessageId}");
        continue;
      }
      await using var scope = receiver.CreateAsyncScope();
      try {
        _ = await scope.ServiceProvider.GetRequiredService<IMessageSecurityContextProvider>()
          .EstablishContextAsync(envelope, scope.ServiceProvider);
      } catch (SecurityContextRequiredException ex) {
        refused.Add($"{envelope.Payload!.GetType().Name} from the {from}: {ex.Message}");
      }
    }
    var kinds = string.Join(", ", traffic.Select(t => t.Envelope.Payload?.GetType().Name).Distinct().Order(StringComparer.Ordinal));
    Console.WriteLine($"{shape}: {traffic.Count} message(s) checked; kinds: {kinds}");

    await Assert.That(traffic.Count).IsGreaterThan(0).Because("a run that sent nothing proves nothing about the gate");
    await Assert.That(unresolved).IsEmpty().Because("every message is checked as the type it was sent as, never as raw JSON, which the gate passes");
    await Assert.That(refused).IsEmpty()
      .Because($"no message the engine sends may be refused under message security; kinds sent: {kinds}\n{string.Join("\n", refused.Distinct())}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because($"{shape} converges as it does without security\n{result.Report}");
  }
}
