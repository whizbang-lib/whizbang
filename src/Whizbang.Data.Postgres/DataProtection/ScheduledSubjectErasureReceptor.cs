// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The built-in bridge that turns a fired <see cref="ScheduledSubjectErasure"/> occurrence into an erasure through
/// <see cref="ISubjectEraser"/> (#3009): the path an erasure asked for directly takes, with the selector that names the
/// occurrence's level and records its origin as scheduled. Lives in the shared Postgres assembly, not
/// <c>Whizbang.Core</c>, because a receptor in Core would make the receptor-discovery generator emit dispatcher
/// registrations that collide with every consumer's, and a schedule needs the Postgres temporal engine anyway. Both data
/// layers register it. Inert, with a warning, when the service registers no subject key store.
/// </summary>
/// <remarks>
/// An erasure is idempotent, so an occurrence delivered again erases nothing more. A failure throws, so the occurrence is
/// retried like any message: an unreachable key store never passes for an erasure.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ScheduledErasureTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/ScheduledSubjectErasureRegistrationTests.cs</tests>
public sealed partial class ScheduledSubjectErasureReceptor(
    IServiceScopeFactory scopeFactory, ILogger<ScheduledSubjectErasureReceptor> logger) : IReceptor<ScheduledSubjectErasure> {
  /// <inheritdoc />
  public async ValueTask HandleAsync(ScheduledSubjectErasure message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    await using var scope = scopeFactory.CreateAsyncScope();
    var eraser = scope.ServiceProvider.GetService<ISubjectEraser>();
    if (eraser is null) {
      LogNoEraser(logger);
      return;
    }
    var selector = message.ToSelector();
    var result = await eraser.EraseManyAsync(selector, dryRun: false, cancellationToken).ConfigureAwait(false);
    LogErased(logger, selector.Level, result.Keys.Count);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "A scheduled erasure fired but this service registers no subject key store, so nothing was erased")]
  static partial void LogNoEraser(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Scheduled erasure fired at level {Level}: {Keys} key(s) destroyed")]
  static partial void LogErased(ILogger logger, SubjectErasureLevel level, int keys);
}

/// <summary>
/// Registers <see cref="ScheduledSubjectErasureReceptor"/> with <see cref="IReceptorRegistry"/> at startup, at the three
/// stages a framework receptor needs (as <c>ScheduledPrefixTruncateReceptorRegistrar</c> does, for the same reason:
/// source-generated discovery sees only the consumer's own receptors). Does nothing when the host has no registry.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/ScheduledSubjectErasureRegistrationTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the logger for the receptor it constructs and hands it straight over, so the category names the type that actually writes the entries.")]
internal sealed class ScheduledSubjectErasureReceptorRegistrar(
    IServiceProvider services, IServiceScopeFactory scopeFactory, ILogger<ScheduledSubjectErasureReceptor> receptorLogger) : IHostedService {
  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    // INullDefault: "no registry" arrives as the turnkey default, and registering into it throws by design.
    if (registry is null or INullDefault) {
      return Task.CompletedTask;
    }
    var receptor = new ScheduledSubjectErasureReceptor(scopeFactory, receptorLogger);
    registry.Register<ScheduledSubjectErasure>(receptor, LifecycleStage.LocalImmediateInline);
    registry.Register<ScheduledSubjectErasure>(receptor, LifecycleStage.PreOutboxInline);
    registry.Register<ScheduledSubjectErasure>(receptor, LifecycleStage.PostInboxInline);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <summary>Registers the registrar; a second call adds nothing.</summary>
  /// <param name="services">The driver's service collection.</param>
  internal static void Register(IServiceCollection services) =>
    // A factory, not a type: naming the constructor keeps activation free of reflection.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ScheduledSubjectErasureReceptorRegistrar>(sp =>
      new ScheduledSubjectErasureReceptorRegistrar(
        sp, sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<ScheduledSubjectErasureReceptor>>())));
}
