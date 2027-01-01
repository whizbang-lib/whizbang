// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A trigger the saga framework publishes from a background path (the stranded-saga sweep, which runs on a maintenance
/// worker with no caller) reaches its receiver with a context the receiver's message security accepts (#3162).
/// </summary>
/// <remarks>
/// <para>
/// The sweep runs each run's share in the run's tenant, and a run with no tenant in the sweep's own context, which is
/// none. A reclaim trigger it published there was stored with no scope; under a policy that refuses anonymous messages
/// the receiver refused it (<see cref="Whizbang.Core.Security.Exceptions.SecurityContextRequiredException"/>), retried
/// it to the attempt limit and dead-lettered it, and the run was never reclaimed.
/// </para>
/// <para>
/// Each test here runs the real generated dispatcher with message security registered and anonymous messages refused,
/// lets the sweep publish from a flow with no ambient scope, and delivers the stored row through the receptor invoker,
/// whose real security provider decides.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Sagas/Services/DispatcherSagaEventEmitter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.Reclaim.cs</code-under-test>
[Category("Saga")]
public class SagaBackgroundTriggerSecurityTests {
  private static readonly DateTimeOffset _now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// The issue's case: a closed run with no tenant and no reclaim armed. The sweep arms its trigger from a flow with no
  /// ambient scope; delivered, the trigger establishes the system's context and the run is reclaimed.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task Sweep_ClosedRunWithNoTenant_ItsTriggerIsAcceptedByAStrictReceiver_AndTheRunIsReclaimedAsync() {
    var runId = Guid.Parse("01900000-0000-7000-8000-000000316201");
    var saga = new BaseSagaModel {
      Id = runId,
      SagaName = ProbeSaga.SagaName,
      EntityId = Guid.Parse("01900000-0000-7000-8000-00000031e201"),
      TotalItems = 1,
      Status = SagaStatus.Completed,
      CompletionEventDispatched = true,
      UpdatedAt = _now - TimeSpan.FromDays(30),
      ClosedAt = _now - TimeSpan.FromDays(30),
    };
    var reclaimer = new RecordingReclaimer();
    await using var host = _strictHost(reclaimer, [new IncompleteSaga(saga, TenantId: null)]);

    _clearAmbientScope();
    await using (var sweepScope = host.Provider.CreateAsyncScope()) {
      var participant = sweepScope.ServiceProvider.GetServices<ISagaWatchdogParticipant>().Single();
      await participant.ArmStrandedSagasAsync(new NoReclaimComing(), CancellationToken.None);
    }

    var row = host.Outbox.Rows.Single(r => r.Payload is SagaReclaimDueEvent);
    await _deliverAsync(host, row.Rehydrate<SagaReclaimDueEvent>());

    await Assert.That(reclaimer.Requests.Select(r => r.RunStreamId)).IsEquivalentTo(new Guid?[] { runId })
      .Because("the trigger the sweep armed must be accepted by a receiver that refuses anonymous messages, and reclaim the run");
  }

  /// <summary>
  /// A run whose trigger was refused and dead-lettered keeps its reclaim claim, which reads as armed, so the saga's own
  /// sweep passes it by. The stranded-saga step's dead-letter release gives the claim back and arms the run again from
  /// the same background flow; that trigger is accepted by the strict receiver and the run is reclaimed (#3162, #3077).
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#a-trigger-that-dead-lettered</docs>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task DeadLetteredTriggerOfARunWithNoTenant_IsArmedAgain_AndTheRunIsReclaimedAsync() {
    var runId = Guid.Parse("01900000-0000-7000-8000-000000316202");
    var closedAt = _now - TimeSpan.FromDays(30);
    var saga = new BaseSagaModel {
      Id = runId,
      SagaName = ProbeSaga.SagaName,
      TotalItems = 1,
      Status = SagaStatus.Completed,
      CompletionEventDispatched = true,
      UpdatedAt = closedAt,
      ClosedAt = closedAt,
    };
    var claims = new ReleasableClaims();
    var reclaimKey = SagaReclaimGuard.ClaimKey(ProbeSaga.SagaName, runId);
    await claims.TryClaimAsync(reclaimKey, Guid.CreateVersion7(), CancellationToken.None);
    var reclaimer = new RecordingReclaimer {
      // As the driver's release does: the refused trigger's claim is given back and the run is named with no tenant.
      Release = async () => {
        await claims.ReleaseAsync(reclaimKey, CancellationToken.None);
        return [new UnarmedClosedRun(ProbeSaga.SagaName, runId, closedAt, TenantId: null, Guid.Empty)];
      },
    };
    await using var host = _strictHost(reclaimer, [new IncompleteSaga(saga, TenantId: null)], claims);

    _clearAmbientScope();
    await using (var sweepScope = host.Provider.CreateAsyncScope()) {
      var participant = sweepScope.ServiceProvider.GetServices<ISagaWatchdogParticipant>().Single();
      await participant.ArmStrandedSagasAsync(new NoReclaimComing(), CancellationToken.None);
    }
    var armedWhileClaimed = host.Outbox.Rows.Count(r => r.Payload is SagaReclaimDueEvent);
    await new StrandedSagaSweepStep(Microsoft.Extensions.Logging.Abstractions.NullLogger<StrandedSagaSweepStep>.Instance)
      .RunAsync(host.Provider, CancellationToken.None);

    await Assert.That(armedWhileClaimed).IsEqualTo(0)
      .Because("the claim of the refused trigger reads as armed, so the saga's own sweep arms nothing");
    var row = host.Outbox.Rows.Single(r => r.Payload is SagaReclaimDueEvent);
    await _deliverAsync(host, row.Rehydrate<SagaReclaimDueEvent>());
    await Assert.That(reclaimer.Requests.Select(r => r.RunStreamId)).IsEquivalentTo(new Guid?[] { runId })
      .Because("the released run is armed again, and this time its trigger is accepted and reclaims it");
    await Assert.That(claims.IsHeld(reclaimKey)).IsTrue().Because("the trigger armed again holds the claim again, once");
  }

  /// <summary>
  /// An operator re-driving a stalled run from a background job, with no ambient scope, arms a watchdog tick the strict
  /// receiver accepts: the re-drive publishes immediately, a publish the scheduled-publish fix of #2864 did not cover.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task ReDriveStalledSaga_FromABackgroundJob_ArmsATickAStrictReceiverAcceptsAsync() {
    var runId = Guid.Parse("01900000-0000-7000-8000-000000316203");
    var saga = new BaseSagaModel {
      Id = runId,
      SagaName = ProbeSaga.SagaName,
      TotalItems = 2,
      Status = SagaStatus.Stalled,
      UpdatedAt = _now - TimeSpan.FromDays(1),
    };
    var claims = new ReleasableClaims();
    await claims.TryClaimAsync(SagaStallGuard.ClaimKey(ProbeSaga.SagaName, runId), Guid.CreateVersion7(), CancellationToken.None);
    await using var host = _strictHost(new RecordingReclaimer(), [new IncompleteSaga(saga, TenantId: null)], claims);

    _clearAmbientScope();
    bool redriven;
    await using (var jobScope = host.Provider.CreateAsyncScope()) {
      var service = (ProbeSagaService)jobScope.ServiceProvider.GetServices<ISagaWatchdogParticipant>().Single();
      redriven = await service.ReDriveStalledSagaAsync(new SagaContext(runId, Guid.Empty), CancellationToken.None);
    }

    await Assert.That(redriven).IsTrue();
    var row = host.Outbox.Rows.Single(r => r.Payload is SagaCompletionWatchdogTickEvent);
    await using var receiving = host.Provider.CreateAsyncScope();
    await Assert.That(async () => await receiving.ServiceProvider.GetRequiredService<IMessageSecurityContextProvider>()
        .EstablishContextAsync(row.Rehydrate<SagaCompletionWatchdogTickEvent>(), receiving.ServiceProvider))
      .ThrowsNothing().Because("a tick stored with no scope is refused by the receiver and the run stays stalled");
  }

  /// <summary>
  /// The guard behind the fix: every self-addressed event the saga framework defines, published through every publish
  /// the saga emitter offers from a flow with no ambient scope, is stored with a scope a receiver that refuses anonymous
  /// messages accepts. A new self-addressed event, or a new publish on the emitter, fails here until it is covered.
  /// </summary>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  [Test]
  [NotInParallel("ScopeContextAccessor")]
  public async Task EverySelfAddressedSagaEvent_PublishedEveryWayWithNoContext_IsAcceptedByAStrictReceiverAsync() {
    await Assert.That(_selfAddressedCases.Select(c => c.EventType)).IsEquivalentTo(
        typeof(SagaReclaimDueEvent).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(ISelfAddressedEvent).IsAssignableFrom(t)))
      .Because("every self-addressed event Whizbang.Sagas defines must be published every way below");
    await Assert.That(typeof(ISagaEventEmitter).GetMethods().Count(m => m.Name.StartsWith("Publish", StringComparison.Ordinal)))
      .IsEqualTo(PUBLISH_METHODS)
      .Because("every publish the saga emitter offers must be one of the ways below");

    var refused = new List<string>();
    foreach (var @case in _selfAddressedCases) {
      refused.AddRange(await @case.RefusedWaysAsync());
    }

    await Assert.That(refused).IsEmpty()
      .Because("a trigger published from a background path with no scope is refused by its receiver and dead-lettered (#3162)");
  }

  /// <summary>The publishes <see cref="ISagaEventEmitter"/> declares; <see cref="SelfAddressedCase{TEvent}"/> uses each.</summary>
  private const int PUBLISH_METHODS = 6;

  private static readonly ISelfAddressedCase[] _selfAddressedCases = [
    new SelfAddressedCase<SagaReclaimDueEvent>(run => new SagaReclaimDueEvent {
      SagaName = ProbeSaga.SagaName, StreamId = run, EntityId = Guid.Empty, ClosedAt = _now }),
    new SelfAddressedCase<SagaAbandonDeadlineEvent>(run => new SagaAbandonDeadlineEvent {
      SagaName = ProbeSaga.SagaName, StreamId = run, EntityId = Guid.Empty, AbandonAfter = TimeSpan.FromHours(1), InitiatedAt = _now }),
    new SelfAddressedCase<SagaCompletionWatchdogTickEvent>(run => new SagaCompletionWatchdogTickEvent {
      SagaName = ProbeSaga.SagaName, StreamId = run, EntityId = Guid.Empty }),
  ];

  private interface ISelfAddressedCase {
    Type EventType { get; }

    /// <summary>Publishes the event every way from a flow with no ambient scope; names each way a strict receiver refuses.</summary>
    Task<IReadOnlyList<string>> RefusedWaysAsync();
  }

  private sealed class SelfAddressedCase<TEvent>(Func<Guid, TEvent> make) : ISelfAddressedCase where TEvent : IEvent {
    public Type EventType => typeof(TEvent);

    public async Task<IReadOnlyList<string>> RefusedWaysAsync() {
      (string Way, Func<ISagaEventEmitter, Guid, Task> Publish)[] ways = [
        ("PublishAsync", (e, run) => e.PublishAsync(make(run))),
        ("PublishAsync unscheduled", (e, run) => e.PublishAsync(make(run), scheduledFor: null)),
        ("PublishAsync scheduled", (e, run) => e.PublishAsync(make(run), _now + TimeSpan.FromHours(1))),
        ("PublishOnceAsync", (e, run) => e.PublishOnceAsync($"k:{run}", make(run), CancellationToken.None)),
        ("PublishOnceAsync scheduled", (e, run) => e.PublishOnceAsync($"k:{run}", make(run), _now + TimeSpan.FromHours(1), CancellationToken.None)),
        ("PublishOnceAsync with a holder", (e, run) => e.PublishOnceAsync($"k:{run}", make(run), Guid.CreateVersion7(), CancellationToken.None)),
        ("PublishOnceInTenantAsync with no tenant", (e, run) => e.PublishOnceInTenantAsync(null, $"k:{run}", make(run), CancellationToken.None)),
      ];
      var refused = new List<string>();
      foreach (var (way, publish) in ways) {
        await using var host = _strictHost(new RecordingReclaimer(), []);
        var run = Guid.CreateVersion7();
        _clearAmbientScope();
        await using (var scope = host.Provider.CreateAsyncScope()) {
          await publish(scope.ServiceProvider.GetRequiredService<ISagaEventEmitter>(), run);
        }
        var row = host.Outbox.Rows.Single(r => r.Payload is TEvent);
        await using var receiving = host.Provider.CreateAsyncScope();
        try {
          await receiving.ServiceProvider.GetRequiredService<IMessageSecurityContextProvider>()
            .EstablishContextAsync(row.Rehydrate<TEvent>(), receiving.ServiceProvider);
        } catch (Whizbang.Core.Security.Exceptions.SecurityContextRequiredException) {
          refused.Add($"{typeof(TEvent).Name} by {way}");
        }
      }
      return refused;
    }
  }

  /// <summary>
  /// A host on this assembly's generated dispatcher whose message security refuses anonymous messages, with
  /// <see cref="ProbeSagaService"/> as the saga the reclaim router finds and the reclaim router registered where the
  /// router registrar registers it.
  /// </summary>
  private static CapturedOutboxHost _strictHost(RecordingReclaimer reclaimer, IReadOnlyList<IncompleteSaga> runs, ReleasableClaims? claims = null) {
    var host = CapturedOutboxHost.Create(services => {
      services.AddWhizbangMessageSecurity(options => options.AllowAnonymous = false);
      services.AddSingleton<IClosedRunReclaimer>(reclaimer);
      if (claims is not null) {
        services.AddSingleton<Whizbang.Core.Dispatch.IClaimedEmissionStore>(claims);
      }
      services.AddScoped<ISagaWatchdogParticipant>(sp => new ProbeSagaService(
        sp.GetRequiredService<ISagaEventEmitter>(), runs, new SagaOptions { TimeProvider = new FixedClock(_now) }));
    });
    host.Provider.GetRequiredService<IReceptorRegistry>().Register(
      new SagaReclaimRouter(host.Provider.GetRequiredService<IServiceScopeFactory>()), LifecycleStage.PreInboxInline);
    return host;
  }

  /// <summary>Delivers a stored row at the stage the inbox invokes the reclaim router, in a scope of its own.</summary>
  private static async Task _deliverAsync<TMessage>(CapturedOutboxHost host, Whizbang.Core.Observability.MessageEnvelope<TMessage> envelope)
      where TMessage : notnull {
    await using var scope = host.Provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(host.Provider.GetRequiredService<IReceptorRegistry>(), scope.ServiceProvider);
    await invoker.InvokeAsync(envelope, LifecycleStage.PreInboxInline);
  }

  private static void _clearAmbientScope() {
    ScopeContextAccessor.CurrentContext = null;
    ScopeContextAccessor.CurrentInitiatingContext = null;
  }

  /// <summary>No tick and no reclaim trigger is coming for any run.</summary>
  private sealed class NoReclaimComing : ISagaWakeLookup {
    public Task<IReadOnlySet<Guid>?> WithPendingWakeAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken)
      => Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
    public Task<IReadOnlySet<Guid>?> WithPendingReclaimAsync(IReadOnlyList<Guid> sagaIds, CancellationToken cancellationToken)
      => Task.FromResult<IReadOnlySet<Guid>?>(new HashSet<Guid>());
  }

  /// <summary>Records each reclaim it is asked for and answers that the run was reclaimed.</summary>
  private sealed class RecordingReclaimer : IClosedRunReclaimer {
    public List<ClosedRunReclaimRequest> Requests { get; } = [];

    /// <summary>What the dead-letter release does and names; none released when unset.</summary>
    public Func<Task<IReadOnlyList<UnarmedClosedRun>>>? Release { get; init; }

    public async Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
        string triggerType, IReadOnlyCollection<string> sagaNames, string closingEventType, int limit, int maxRearms,
        CancellationToken cancellationToken = default) =>
      Release is null ? [] : await Release();

    public Task<ClosedRunReclaimResult> ReclaimAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken = default) {
      Requests.Add(request);
      return Task.FromResult(new ClosedRunReclaimResult(ClosedRunReclaimStatus.Reclaimed, EligibleAt: null, ItemStreams: 0, EventsTruncated: 0));
    }
  }

  /// <summary>Claims keys as the claim table does: the first caller wins until the key is released; it answers which are held.</summary>
  private sealed class ReleasableClaims : Whizbang.Core.Dispatch.IClaimedEmissionStore {
    private readonly Lock _lock = new();
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);

    public bool IsHeld(string claimKey) {
      lock (_lock) {
        return _claimed.Contains(claimKey);
      }
    }

    public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) {
      lock (_lock) {
        return Task.FromResult(_claimed.Add(claimKey));
      }
    }

    public Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) {
      lock (_lock) {
        return Task.FromResult<IReadOnlySet<string>?>(claimKeys.Where(_claimed.Contains).ToHashSet(StringComparer.Ordinal));
      }
    }

    public Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken) {
      lock (_lock) {
        return Task.FromResult(_claimed.Remove(claimKey));
      }
    }
  }

  private sealed class FixedClock(DateTimeOffset now) : TimeProvider {
    public override DateTimeOffset GetUtcNow() => now;
  }
}
