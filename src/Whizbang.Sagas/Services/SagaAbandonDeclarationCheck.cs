// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Refuses to start a host with a registered saga service whose saga has no abandon timeframe, naming the saga.
/// </summary>
/// <remarks>
/// <para>
/// Every saga declares how long a run may go without an outcome before it is abandoned: a <c>[Saga]</c> through
/// <c>AbandonAfter</c>, which the build requires, and a hand-written saga service through
/// <c>AddSagaService(sagaName, abandonAfter)</c>. A participant registered some other way, or under a saga name other
/// than the one it declared, would run with no deadline at all, so its runs could never be abandoned. The host stops
/// at start instead, before any run begins.
/// </para>
/// <para>
/// Each participant is resolved once, in a scope of its own, to read its saga name; nothing else runs and nothing
/// touches the database.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Creates the scope the participants are resolved in.</param>
/// <param name="options">The host's saga options, which answer each saga's timeframe.</param>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaAbandonDeclarationTests.cs:AddSagaService_ParticipantWithoutAbandonAfter_FailsHostStartAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaAbandonDeclarationTests.cs:AddSagaService_DeclaredTimeframe_IsTheHostsAsync</tests>
public sealed class SagaAbandonDeclarationCheck(IServiceScopeFactory scopeFactory, SagaOptions options) : IHostedService {

  /// <inheritdoc/>
  /// <exception cref="InvalidOperationException">A registered saga service's saga has no abandon timeframe.</exception>
  public async Task StartAsync(CancellationToken cancellationToken) {
    await using var scope = scopeFactory.CreateAsyncScope();
    var undeclared = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>()
      .Select(p => p.SagaName)
      .Where(name => options.AbandonAfterFor(name) is null)
      .Distinct(StringComparer.Ordinal)
      .ToList();
    if (undeclared.Count > 0) {
      throw new InvalidOperationException(
        $"Saga service(s) {string.Join(", ", undeclared.Select(n => $"'{n}'"))} declare no abandon timeframe: how long a run "
        + "may go without an outcome before it is abandoned and rolled back. Register a hand-written saga service with "
        + "AddSagaService<TService>(sagaName, abandonAfter), naming the saga it publishes under, or declare "
        + "AbandonAfter on its [Saga] attribute.");
    }
  }

  /// <inheritdoc/>
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
