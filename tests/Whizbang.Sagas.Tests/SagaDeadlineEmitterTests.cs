// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Security;
using Whizbang.Core.Temporal;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// #3412: <see cref="DispatcherSagaEventEmitter"/> arms a run's deadline through the saga deadline scheduler when the
/// host has the temporal engine and the deadline would be published as the system for all tenants; in every other case
/// it publishes the deadline on schedule under its claim, as before. Mirrors the scheduled-publish tests of
/// <see cref="DispatcherSagaEventEmitterTests"/>, with a recording scheduler in place of the outbox.
/// </summary>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Sagas/Services/DispatcherSagaEventEmitter.cs</code-under-test>
[NotInParallel("ScopeContextAccessor")]
public class SagaDeadlineEmitterTests {
  private const string KEY = "saga-deadline:S:1";
  private static readonly DateTimeOffset _at = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
  private static readonly SelfAddress _address = new("saga-events", "service-a");

  private sealed class RecordingScheduler : ISagaDeadlineScheduler {
    public List<SagaDeadline> Set { get; } = [];
    public List<(Guid Saga, string Name)> Canceled { get; } = [];
    public Exception? Fails { get; set; }
    public Action? OnSet { get; set; }

    public Task<ScheduleHandle> SetDeadlineAsync(SagaDeadline deadline, CancellationToken cancellationToken = default) {
      if (Fails is { } failure) {
        return Task.FromException<ScheduleHandle>(failure);
      }
      Set.Add(deadline);
      OnSet?.Invoke();
      return Task.FromResult(new ScheduleHandle(Guid.CreateVersion7(), deadline.At, true));
    }

    public Task<ScheduleHandle> SetDeadlineAsync(
        Guid sagaStreamId, string deadlineName, DateTimeOffset at, string eventType, Guid authorityPrincipalId, string? authorityClaimsJson = null,
        string? eventDataJson = null, string? scopeJson = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> CancelDeadlineAsync(Guid sagaStreamId, string deadlineName, CancellationToken cancellationToken = default) {
      Canceled.Add((sagaStreamId, deadlineName));
      return Task.FromResult(true);
    }

    public Guid DeadlineScheduleId(Guid sagaStreamId, string deadlineName) => throw new NotSupportedException();
  }

  private sealed class Claims : IClaimedEmissionStore {
    public HashSet<string> Held { get; } = [];
    public bool CannotTell { get; init; }
    public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) => Task.FromResult(Held.Add(claimKey));
    public Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlySet<string>?>(CannotTell ? null : claimKeys.Where(Held.Contains).ToHashSet());
    public Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken) => Task.FromResult(Held.Remove(claimKey));
  }

  private static SagaAbandonDeadlineEvent _deadline(Guid saga) => new() {
    SagaName = "S",
    StreamId = saga,
    EntityId = Guid.CreateVersion7(),
    AbandonAfter = TimeSpan.FromDays(2),
    InitiatedAt = _at - TimeSpan.FromDays(2),
  };

  private static void _noContext() {
    ScopeContextAccessor.CurrentContext = null;
    ScopeContextAccessor.CurrentInitiatingContext = null;
  }

  private static (DispatcherSagaEventEmitter Emitter, AddressingDispatcher Dispatcher, RecordingScheduler Scheduler, Claims Claims) _build(
      SagaOptions? options = null, Claims? claims = null) {
    var dispatcher = new AddressingDispatcher { Address = _address };
    var scheduler = new RecordingScheduler();
    claims ??= new Claims();
    return (new DispatcherSagaEventEmitter(dispatcher, claims, reclaimer: null, scheduler, options), dispatcher, scheduler, claims);
  }

  [Test]
  public async Task ADeadline_ArmedWithNoContext_IsAScheduleAddressedToThisService_ThatRunsAsTheSystemAsync() {
    _noContext();
    var (emitter, dispatcher, scheduler, claims) = _build();
    var saga = Guid.CreateVersion7();
    var deadline = _deadline(saga);

    var armed = await emitter.ArmDeadlineAsync(KEY, saga, SagaDeadlineGuard.ABANDON_DEADLINE, deadline, _at, CancellationToken.None);

    await Assert.That(armed).IsTrue();
    var set = scheduler.Set.Single();
    await Assert.That((set.SagaStreamId, set.Name, set.At)).IsEqualTo((saga, "abandon", _at));
    await Assert.That(set.EventType).IsEqualTo(TypeNameFormatter.Format(typeof(SagaAbandonDeadlineEvent)));
    await Assert.That(set.RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants)
      .Because("a deadline published with no context is published as the system for all tenants (#2864), and so is its schedule");
    await Assert.That(set.AuthorityPrincipalId).IsEqualTo(Guid.Empty);
    await Assert.That((set.Destination, set.Target)).IsEqualTo(("saga-events", "service-a"))
      .Because("it is sent where the dispatcher sends the event when it publishes it: to this service");
    await Assert.That(dispatcher.Asked.Single()).IsEqualTo(typeof(SagaAbandonDeadlineEvent));
    using var payload = JsonDocument.Parse(set.EventDataJson!);
    var stored = JsonSerializer.Deserialize(set.EventDataJson!, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaAbandonDeadlineEvent>())!;
    await Assert.That((stored.SagaName, stored.StreamId, stored.EntityId, stored.AbandonAfter, stored.InitiatedAt))
      .IsEqualTo((deadline.SagaName, deadline.StreamId, deadline.EntityId, deadline.AbandonAfter, deadline.InitiatedAt))
      .Because("the schedule carries the deadline's event as the service's serializer writes it");
    await Assert.That(claims.Held).Contains(KEY);
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(0).Because("nothing is published on schedule");
  }

  [Test]
  public async Task ADeadline_ArmedAsTheSystemForAllTenants_IsAScheduleTooAsync() {
    _noContext();
    var (emitter, dispatcher, scheduler, _) = _build();
    var saga = Guid.CreateVersion7();

    var armed = await ((ISagaEventEmitter)emitter).RunInTenantAsync(null,
      ct => emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, ct), CancellationToken.None);

    await Assert.That(armed).IsTrue();
    await Assert.That(scheduler.Set.Single().RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants)
      .Because("the sweep of a saga with no tenant runs as the system for all tenants, which is what the schedule says");
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(0);
  }

  [Test]
  public async Task ADeadline_ArmedInACallersContext_IsPublishedOnScheduleInItAsync() {
    _noContext();
    var (emitter, dispatcher, scheduler, claims) = _build();
    var saga = Guid.CreateVersion7();

    var inATenant = await ((ISagaEventEmitter)emitter).RunInTenantAsync("tenant-a",
      ct => emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, ct), CancellationToken.None);
    var tenantOfThePublish = dispatcher.LastOptionsScope?.TenantId;
    var asAUser = await dispatcher.RunAs("user-7").ForAllTenants().RunAsync(
      ct => emitter.ArmDeadlineAsync("saga-deadline:S:2", saga, "abandon", _deadline(saga), _at, ct), CancellationToken.None);

    await Assert.That((inATenant, asAUser)).IsEqualTo((true, true));
    await Assert.That(scheduler.Set).IsEmpty()
      .Because("a schedule's run-as cannot carry a caller's own context, so the deadline is published in it, as before");
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(2);
    await Assert.That(tenantOfThePublish).IsEqualTo("tenant-a");
    await Assert.That(dispatcher.LastOptionsScope?.UserId).IsEqualTo("user-7");
    await Assert.That(dispatcher.LastCapturedOptions!.ScheduledFor).IsEqualTo((DateTimeOffset?)_at);
    await Assert.That(claims.Held).Contains(KEY);
  }

  [Test]
  public async Task ASystemContext_ThatNamesMoreThanAllTenants_IsACallersContextAsync() {
    _noContext();
    var (emitter, dispatcher, scheduler, _) = _build();
    var saga = Guid.CreateVersion7();
    var contexts = new[] {
      _system(new PerspectiveScope { UserId = "SYSTEM", TenantId = TenantConstants.AllTenants, CustomerId = "customer-1" }),
      _system(new PerspectiveScope { UserId = "SYSTEM", TenantId = TenantConstants.AllTenants, OrganizationId = "org-1" }),
      _system(new PerspectiveScope { UserId = "SYSTEM", TenantId = TenantConstants.AllTenants, Extensions = [new ScopeExtension("region", "eu")] }),
      _system(new PerspectiveScope { UserId = "SYSTEM", TenantId = TenantConstants.AllTenants }, new Dictionary<string, string> { ["role"] = "ops" }),
    };

    try {
      for (var i = 0; i < contexts.Length; i++) {
        ScopeContextAccessor.CurrentContext = contexts[i];
        _ = await emitter.ArmDeadlineAsync($"saga-deadline:S:{i}", saga, "abandon", _deadline(saga), _at, CancellationToken.None);
      }
    } finally {
      _noContext();
    }

    await Assert.That(scheduler.Set).IsEmpty().Because("each of these carries something the system for all tenants does not");
    await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(contexts.Length);
  }

  private static ImmutableScopeContext _system(PerspectiveScope scope, Dictionary<string, string>? claims = null) =>
    new(new SecurityExtraction {
      Scope = scope,
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = claims ?? [],
      Source = "test",
      ContextType = SecurityContextType.System,
      EffectivePrincipal = "SYSTEM",
    }, shouldPropagate: true);

  [Test]
  public async Task ADeadline_WithNoTemporalEngine_OrSwitchedOff_OrFromAServiceWithNoName_IsPublishedOnScheduleAsync() {
    _noContext();
    var saga = Guid.CreateVersion7();
    var noEngineDispatcher = new AddressingDispatcher { Address = _address };
    var noEngine = new DispatcherSagaEventEmitter(noEngineDispatcher, new Claims(), reclaimer: null, deadlines: null, options: null);
    var (switchedOff, switchedOffDispatcher, switchedOffScheduler, _) = _build(new SagaOptions { ArmDeadlinesThroughTheScheduler = false });
    var (noName, noNameDispatcher, noNameScheduler, _) = _build();
    noNameDispatcher.Address = null;
    var plainDispatcher = new RecordingDispatcher();
    var plainScheduler = new RecordingScheduler();
    var notAResolver = new DispatcherSagaEventEmitter(plainDispatcher, new Claims(), reclaimer: null, plainScheduler, options: null);

    var armed = new[] {
      await noEngine.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None),
      await switchedOff.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None),
      await noName.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None),
      await notAResolver.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None),
    };

    await Assert.That(armed).IsEquivalentTo([true, true, true, true]);
    foreach (var dispatcher in new[] { noEngineDispatcher, switchedOffDispatcher, noNameDispatcher, plainDispatcher }) {
      await Assert.That(dispatcher.OptionsCallCount).IsEqualTo(1).Because("the deadline is published on schedule, as a host with no engine always did");
      await Assert.That(dispatcher.LastCapturedOptions!.ScheduledFor).IsEqualTo((DateTimeOffset?)_at);
      await Assert.That(dispatcher.LastOptionsScope?.UserId).IsEqualTo("SYSTEM");
    }
    await Assert.That(switchedOffScheduler.Set).IsEmpty();
    await Assert.That(noNameScheduler.Set).IsEmpty();
    await Assert.That(plainScheduler.Set).IsEmpty();
  }

  [Test]
  public async Task ADeadline_AlreadyClaimed_IsNotStoredAgainAsync() {
    _noContext();
    var (emitter, _, scheduler, claims) = _build();
    var saga = Guid.CreateVersion7();

    var first = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);
    var second = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at.AddDays(1), CancellationToken.None);

    await Assert.That((first, second)).IsEqualTo((true, false));
    await Assert.That(scheduler.Set.Count).IsEqualTo(1)
      .Because("a redelivered initiation does not move, or arm again, a deadline that may already have fired");
    await Assert.That(scheduler.Set.Single().At).IsEqualTo(_at);
    await Assert.That(claims.Held.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ADeadline_ThatCannotBeStored_TakesNoClaimAsync() {
    _noContext();
    var (emitter, _, scheduler, claims) = _build();
    var saga = Guid.CreateVersion7();
    scheduler.Fails = new InvalidOperationException("database down");

    await Assert.That(() => emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None))
      .ThrowsExactly<InvalidOperationException>();
    scheduler.Fails = null;
    var retried = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);

    await Assert.That(retried).IsTrue().Because("no claim stood for the deadline that was not stored, so the next tick arms it");
    await Assert.That(scheduler.Set.Count).IsEqualTo(1);
    await Assert.That(claims.Held).Contains(KEY);
  }

  [Test]
  public async Task ADeadline_StoredWhenAnotherCallerClaims_ReportsItDidNotArmAsync() {
    _noContext();
    var (emitter, _, scheduler, claims) = _build();
    var saga = Guid.CreateVersion7();
    // Another instance arms the same deadline between this one's read of the claim and its own claim.
    scheduler.OnSet = () => claims.Held.Add(KEY);

    var armed = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);

    await Assert.That(armed).IsFalse().Because("the other caller armed it; both stored the same keyed deadline, at the same time");
    await Assert.That(scheduler.Set.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ADeadline_WithNoClaimStore_OrOneThatCannotTell_IsStoredAsync() {
    _noContext();
    var saga = Guid.CreateVersion7();
    var noStoreScheduler = new RecordingScheduler();
    var noStore = new DispatcherSagaEventEmitter(new AddressingDispatcher { Address = _address }, claims: null, reclaimer: null, noStoreScheduler, options: null);
    var cannotTell = new Claims { CannotTell = true };
    var (emitter, _, scheduler, _) = _build(claims: cannotTell);

    var armedWithNoStore = await noStore.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);
    var armed = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);
    var again = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);

    await Assert.That(armedWithNoStore).IsTrue().Because("with no claim store the keyed deadline is stored, and storing it again only moves it");
    await Assert.That(noStoreScheduler.Set.Count).IsEqualTo(1);
    await Assert.That((armed, again)).IsEqualTo((true, false))
      .Because("a store that cannot say what is held still claims once: the second caller stores the same deadline and loses the claim");
    await Assert.That(scheduler.Set.Count).IsEqualTo(2);
  }

  [Test]
  public async Task CancelDeadline_CancelsTheSchedule_OrNothingWithNoSchedulerAsync() {
    var saga = Guid.CreateVersion7();
    var (emitter, _, scheduler, _) = _build();
    var (switchedOff, _, switchedOffScheduler, _) = _build(new SagaOptions { ArmDeadlinesThroughTheScheduler = false });
    var noEngine = new DispatcherSagaEventEmitter(new RecordingDispatcher(), new Claims());

    var canceled = await emitter.CancelDeadlineAsync(saga, "abandon", CancellationToken.None);
    var withTheSwitchOff = await switchedOff.CancelDeadlineAsync(saga, "abandon", CancellationToken.None);
    var withNoEngine = await noEngine.CancelDeadlineAsync(saga, "abandon", CancellationToken.None);

    await Assert.That((canceled, withTheSwitchOff, withNoEngine)).IsEqualTo((true, false, false));
    await Assert.That(scheduler.Canceled.Single()).IsEqualTo((saga, "abandon"));
    await Assert.That(switchedOffScheduler.Canceled).IsEmpty();
  }

  [Test]
  public async Task EmitterDefaults_ArmADeadlineByPublishingItOnSchedule_AndCancelNothingAsync() {
    var minimal = new ScheduledOnlyEmitter();
    ISagaEventEmitter emitter = minimal;
    var saga = Guid.CreateVersion7();

    var armed = await emitter.ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);
    var canceled = await emitter.CancelDeadlineAsync(saga, "abandon", CancellationToken.None);

    await Assert.That(armed).IsTrue();
    await Assert.That(minimal.Scheduled.Single()).IsEqualTo((KEY, _at))
      .Because("an emitter written before deadlines could be canceled publishes one on schedule under its claim");
    await Assert.That(canceled).IsFalse();
  }

  [Test]
  public async Task Configuration_SwitchesTheSchedulerOffAsync() {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:Sagas:ArmDeadlinesThroughTheScheduler"] = "false" }).Build();
    var configured = new ServiceCollection();
    configured.AddSingleton<IConfiguration>(configuration);
    configured.AddWhizbangSagas();
    var defaults = new ServiceCollection();
    defaults.AddWhizbangSagas();
    await using var configuredProvider = configured.BuildServiceProvider();
    await using var defaultProvider = defaults.BuildServiceProvider();

    await Assert.That(configuredProvider.GetRequiredService<SagaOptions>().ArmDeadlinesThroughTheScheduler).IsFalse();
    await Assert.That(defaultProvider.GetRequiredService<SagaOptions>().ArmDeadlinesThroughTheScheduler).IsTrue()
      .Because("a host that configures nothing arms its deadlines through the scheduler when it has the temporal engine");
  }

  [Test]
  public async Task TheContainer_GivesTheEmitterTheScheduler_WhenTheDriverRegistersItAsync() {
    _noContext();
    var scheduler = new RecordingScheduler();
    var dispatcher = new AddressingDispatcher { Address = _address };
    var services = new ServiceCollection();
    services.AddSingleton<IDispatcher>(dispatcher);
    services.AddSingleton<IClaimedEmissionStore>(new Claims());
    services.AddSingleton<IClosedRunReclaimer>(new NoReclaimer());
    services.AddSingleton<ISagaDeadlineScheduler>(scheduler);
    services.AddWhizbangSagas();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var saga = Guid.CreateVersion7();

    var armed = await scope.ServiceProvider.GetRequiredService<ISagaEventEmitter>()
      .ArmDeadlineAsync(KEY, saga, "abandon", _deadline(saga), _at, CancellationToken.None);

    await Assert.That(armed).IsTrue();
    await Assert.That(scheduler.Set.Count).IsEqualTo(1).Because("the registered emitter arms through the scheduler the driver registered");
  }

  private sealed class NoReclaimer : IClosedRunReclaimer {
    public Task<ClosedRunReclaimResult> ReclaimAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private sealed class ScheduledOnlyEmitter : ISagaEventEmitter {
    public List<(string Key, DateTimeOffset At)> Scheduled { get; } = [];
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent => Task.CompletedTask;
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent => Task.FromResult(true);
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, DateTimeOffset scheduledFor, CancellationToken cancellationToken) where TEvent : IEvent {
      Scheduled.Add((claimKey, scheduledFor));
      return Task.FromResult(true);
    }
  }
}
