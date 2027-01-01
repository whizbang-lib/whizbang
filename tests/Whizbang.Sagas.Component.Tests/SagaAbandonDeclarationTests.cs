// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A hand-written saga service declares its abandon timeframe where it registers, and a host whose registered saga
/// service has none refuses to start, naming the saga (#2693, decision 13): no run of it could ever be abandoned.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/SagaAbandonDeclarationCheck.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaServiceCollectionExtensions.cs</code-under-test>
[Category("Component")]
[Category("Saga")]
public class SagaAbandonDeclarationTests {

  /// <summary>
  /// A participant registered without a timeframe (directly, or under a saga name other than the one it declared) stops
  /// the host at start, and the message names the saga and the registration that fixes it.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  public async Task AddSagaService_ParticipantWithoutAbandonAfter_FailsHostStartAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangSagas();
    services.AddSagaService<DeclaredSaga>(DeclaredSaga.NAME, TimeSpan.FromHours(1));
    services.AddScoped<ISagaWatchdogParticipant>(_ => new NamedParticipant("UndeclaredSagaForTheStartCheck"));
    await using var provider = services.BuildServiceProvider();
    var check = provider.GetServices<IHostedService>().OfType<SagaAbandonDeclarationCheck>().Single();

    var thrown = await Assert.That(() => check.StartAsync(CancellationToken.None)).ThrowsExactly<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("'UndeclaredSagaForTheStartCheck'").And.Contains("AddSagaService");
    await Assert.That(thrown.Message).DoesNotContain(DeclaredSaga.NAME).Because("only the saga with no timeframe is named");
  }

  /// <summary>
  /// The timeframe a host declares through <c>AddSagaService</c> is the host's own: the host starts, and the options
  /// answer it for that saga.
  /// </summary>
  [Test]
  public async Task AddSagaService_DeclaredTimeframe_IsTheHostsAsync() {
    var services = new ServiceCollection();
    services.AddSagaService<DeclaredSaga>(DeclaredSaga.NAME, TimeSpan.FromHours(6));
    await using var provider = services.BuildServiceProvider();
    var check = provider.GetServices<IHostedService>().OfType<SagaAbandonDeclarationCheck>().Single();

    await check.StartAsync(CancellationToken.None);
    await check.StopAsync(CancellationToken.None);

    await Assert.That(provider.GetRequiredService<SagaOptions>().AbandonAfterFor(DeclaredSaga.NAME)).IsEqualTo((TimeSpan?)TimeSpan.FromHours(6));
  }

  /// <summary>A saga service the host registered, declaring its own saga name.</summary>
  internal sealed class DeclaredSaga : ISagaWatchdogParticipant, ISagaRunStreamOwner {
    // A participant with no runs of its own: there is no run stream to register.
    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) { }

    public const string NAME = "DeclaredSagaForTheStartCheck";
    public string SagaName => NAME;
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
  }

  private sealed class NamedParticipant(string name) : ISagaWatchdogParticipant {
    public string SagaName => name;
    public Task<WatchdogTickOutcome> TryRecoverViaWatchdogTickAsync(SagaCompletionWatchdogTickEvent tick, CancellationToken cancellationToken) =>
      Task.FromResult(WatchdogTickOutcome.ReArmed);
    public Task<SagaCancelAccepted> CancelAsync(CancelSagaCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<bool> AbandonAtDeadlineAsync(SagaAbandonDeadlineEvent deadline, CancellationToken cancellationToken) => Task.FromResult(false);
  }
}
