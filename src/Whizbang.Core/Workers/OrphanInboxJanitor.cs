// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Snapshot of locally-handled CLR message type names captured at DI-registration time. Slice
/// 3 of the resilient-transport plan uses this to let the orphan-inbox janitor know which
/// types are handled in this service without needing the source generator to emit an
/// enumeration of receptor target types.
/// </summary>
/// <remarks>
/// Built once during <c>AddOrphanInboxJanitor</c> by walking the
/// <see cref="IServiceCollection"/> for <c>IReceptor&lt;TMessage&gt;</c> /
/// <c>IReceptor&lt;TMessage,TResponse&gt;</c> registrations and collecting their generic
/// message-type arguments. Everything the consumer registry enumerates
/// (<see cref="IConsumerRegistry.GetConsumedMessages"/>) is unioned at janitor run time.
/// </remarks>
public sealed class HandledReceptorTypeSnapshot {
  /// <summary>The set of CLR types known to be handled by an <c>IReceptor</c> in this service.</summary>
  public IReadOnlyCollection<Type> ReceptorMessageTypes { get; }

  /// <summary>Constructs a snapshot from the supplied set.</summary>
  public HandledReceptorTypeSnapshot(IReadOnlyCollection<Type> receptorMessageTypes) {
    ArgumentNullException.ThrowIfNull(receptorMessageTypes);
    ReceptorMessageTypes = receptorMessageTypes;
  }
}

/// <summary>
/// Background service that runs <see cref="IWorkCoordinator.PurgeOrphanInboxAsync"/> once at
/// host startup, deleting <c>wh_inbox</c> rows whose <c>message_type</c> is not handled by
/// any local receptor or perspective. Companion to slice 2's receive-time filter.
/// </summary>
/// <docs>operations/workers/orphan-inbox-janitor</docs>
[SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates",
  Justification = "Startup-once path with infrequent log calls; LoggerMessage overhead not justified.")]
[SuppressMessage("Usage", "CA1873:Evaluation may be expensive",
  Justification = "Startup-once path; argument evaluation cost is negligible.")]
public sealed partial class OrphanInboxJanitor : BackgroundService {
  private readonly IServiceProvider _services;
  private readonly HandledReceptorTypeSnapshot _receptorSnapshot;
  private readonly ILogger<OrphanInboxJanitor> _logger;

  /// <summary>Constructs the janitor with required services and snapshot.</summary>
  public OrphanInboxJanitor(
      IServiceProvider services,
      HandledReceptorTypeSnapshot receptorSnapshot,
      ILogger<OrphanInboxJanitor> logger) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(receptorSnapshot);
    _services = services;
    _receptorSnapshot = receptorSnapshot;
    _logger = logger ?? NullLogger<OrphanInboxJanitor>.Instance;
  }

  /// <inheritdoc />
  /// <remarks>
  /// The sweep used to run inline in <c>StartAsync</c>, which both BLOCKED host startup (every
  /// later hosted service waited on the purge) and skipped the schema gate (a DELETE issued
  /// against a possibly-unmigrated schema). It now runs here, in the background, and the host starts
  /// the janitor at Accept commands (#1636).
  /// </remarks>
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    try {
      _ = await PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _logger.LogError(ex, "OrphanInboxJanitor startup sweep failed; service continues");
    }
  }

  /// <summary>
  /// One purge now (#3290): the startup sweep, run again on demand by an operator's run request on the duty holder.
  /// </summary>
  /// <param name="stoppingToken">Shutdown.</param>
  /// <returns>How many orphan inbox rows were purged; 0 when there is no coordinator or no locally handled type.</returns>
  /// <docs>operations/infrastructure/run-on-demand#running-other-workers-now</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs:TheOrphanInboxJanitor_IsANameOnlyWhereTheJanitorIsRegisteredAsync</tests>
  public async Task<int> PurgeOnceAsync(CancellationToken stoppingToken) {
    using var scope = _services.CreateScope();
    var coordinator = scope.ServiceProvider.GetService<IWorkCoordinator>();
    if (coordinator is null) {
      _logger.LogDebug("OrphanInboxJanitor skipped: no IWorkCoordinator registered");
      return 0;
    }

    var handledTypeNames = await _collectHandledTypeNamesAsync(scope.ServiceProvider, coordinator, stoppingToken);
    if (handledTypeNames.Count == 0) {
      _logger.LogInformation("OrphanInboxJanitor skipped: no locally-handled types, so it refuses to purge to avoid emptying the inbox during cold start");
      return 0;
    }

    var purged = await coordinator.PurgeOrphanInboxAsync(handledTypeNames, stoppingToken);
    if (purged.Count == 0) {
      _logger.LogInformation("OrphanInboxJanitor: no orphan inbox rows to purge ({HandledTypeCount} handled types)", handledTypeNames.Count);
    } else {
      _logger.LogInformation("OrphanInboxJanitor: purged {PurgedCount} orphan inbox rows ({HandledTypeCount} handled types)",
        purged.Count, handledTypeNames.Count);
      foreach (var group in purged.GroupBy(p => p.MessageType)) {
        _logger.LogInformation("  → {Count}× {MessageType}", group.Count(), group.Key);
      }
    }
    return purged.Count;
  }

  private async Task<List<string>> _collectHandledTypeNamesAsync(
      IServiceProvider scopedProvider, IWorkCoordinator coordinator, CancellationToken cancellationToken) {
    var names = new HashSet<string>(StringComparer.Ordinal);

    foreach (var t in _receptorSnapshot.ReceptorMessageTypes) {
      // The wire form (#2267); a type with no name (an open generic's parameter) has none to compare.
      if (TypeNameFormatter.TryFormatClrTypeName(t, out _)) {
        names.Add(TypeNameFormatter.Format(t));
      }
    }

    // #2058: what this service consumes comes from the one consumer registry (perspectives, lifecycle receptors, tags,
    // composites and collectives included), not from the perspective event list alone.
    var consumerRegistry = scopedProvider.GetService<IConsumerRegistry>();
    if (consumerRegistry != null) {
      foreach (var consumed in consumerRegistry.GetConsumedMessages()) {
        names.Add(consumed.TypeName);
      }
    }

    var rawRegistry = scopedProvider.GetService<IRawReceptorRegistry>();
    if (rawRegistry != null) {
      foreach (var name in rawRegistry.RegisteredTypeNames) {
        names.Add(name);
      }
    }

    // #2066: a pending type the receive boundary keeps with no consumer (an absorbed namespace, stored so a later
    // perspective can rebuild from it) is not an orphan. Asked only when something is already handled, so the caller's
    // cold-start guard still refuses to purge on an empty registry.
    if (names.Count > 0) {
      var keeps = ConsumedMessageTypes.Keeps(scopedProvider);
      var pending = await coordinator.GetPendingInboxMessageTypesAsync(cancellationToken);
      names.UnionWith(pending.Where(type => keeps(type)));
    }

    return [.. names];
  }
}
