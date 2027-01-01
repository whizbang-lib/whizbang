// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.RunControl;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>An options monitor a test changes by hand; <see cref="Set"/> raises the change.</summary>
internal sealed class TestOptionsMonitor(OperatingModeOptions value) : IOptionsMonitor<OperatingModeOptions> {
  private readonly List<Action<OperatingModeOptions, string?>> _listeners = [];

  public OperatingModeOptions CurrentValue { get; private set; } = value;

  public OperatingModeOptions Get(string? name) => CurrentValue;

  public IDisposable OnChange(Action<OperatingModeOptions, string?> listener) {
    _listeners.Add(listener);
    return new Unsubscribe(() => _listeners.Remove(listener));
  }

  public void Set(OperatingModeOptions options) {
    CurrentValue = options;
    foreach (var listener in _listeners.ToList()) {
      listener(options, null);
    }
  }

  public int Listeners => _listeners.Count;

  private sealed class Unsubscribe(Action action) : IDisposable {
    public void Dispose() => action();
  }

  public static TestOptionsMonitor Of(string mode = OperatingModes.NORMAL, string? environmentId = null, params ProtectedNamespace[] protectedNamespaces) {
    var options = new OperatingModeOptions { Mode = mode, EnvironmentId = environmentId };
    foreach (var ns in protectedNamespaces) {
      options.Fence.ProtectedNamespaces.Add(ns);
    }
    return new TestOptionsMonitor(options);
  }
}

/// <summary>An in-memory binding store; counts writes.</summary>
internal sealed class FakeBindingStore : IEnvironmentBindingStore {
  public string Host { get; set; } = "db.example";
  public string Database { get; set; } = "app";
  public EnvironmentBinding? Binding { get; set; }
  public EnvironmentBinding? RaceWinner { get; set; }
  public List<(EnvironmentBinding Binding, string Reason)> Rebinds { get; } = [];
  public List<EnvironmentBinding> Provisionals { get; } = [];
  public int Binds { get; private set; }
  public Exception? FailRead { get; set; }
  public Exception? AlwaysFail { get; set; }

  public Task<(string Host, string Database)> CurrentDatabaseAsync(CancellationToken cancellationToken) =>
    Task.FromResult((Host, Database));

  /// <summary>Called on every read, before it answers: the signal a test waits on.</summary>
  public Action? OnRead { get; set; }

  public Task<EnvironmentBinding?> ReadBindingAsync(CancellationToken cancellationToken) {
    OnRead?.Invoke();
    if (AlwaysFail is { } always) {
      throw always;
    }
    if (FailRead is { } failure) {
      FailRead = null;
      throw failure;
    }
    return Task.FromResult(Binding);
  }

  public Task<EnvironmentBinding> BindAsync(EnvironmentBinding binding, CancellationToken cancellationToken) {
    Binds++;
    Binding ??= RaceWinner ?? binding;
    return Task.FromResult(Binding);
  }

  public Task<EnvironmentBinding?> ReadProvisionalAsync(EnvironmentIdentity current, CancellationToken cancellationToken) =>
    Task.FromResult(Provisionals.FirstOrDefault(p => p.Identity == current));

  public Task<EnvironmentBinding> RecordProvisionalAsync(EnvironmentBinding provisional, CancellationToken cancellationToken) {
    var existing = Provisionals.FirstOrDefault(p => p.Identity == provisional.Identity);
    if (existing is not null) {
      return Task.FromResult(existing);
    }
    Provisionals.Add(provisional);
    return Task.FromResult(provisional);
  }

  public Task RebindAsync(EnvironmentBinding binding, string reason, CancellationToken cancellationToken) {
    Provisionals.Clear();
    Binding = binding;
    Rebinds.Add((binding, reason));
    return Task.CompletedTask;
  }
}

/// <summary>An in-memory broker marker.</summary>
internal sealed class FakeBrokerMarker(string ns = "bus.example") : IEnvironmentBrokerMarker {
  public string BrokerNamespace { get; } = ns;
  public Guid? Marker { get; set; }
  public bool Unverifiable { get; set; }
  public List<(Guid Id, bool Claim)> Checks { get; } = [];
  public List<Guid> Writes { get; } = [];

  /// <summary>Another binding that claims an unmarked broker in the moment between this check's read and its write.</summary>
  public Guid? ClaimRaceWinner { get; set; }

  /// <summary>A marker another instance writes in the moment between this instance's read and its claim.</summary>
  public Guid? MarkedBeforeTheClaim { get; set; }

  public Task<BrokerMarkerCheck> CheckAsync(Guid bindingId, bool claimIfAbsent, CancellationToken cancellationToken) {
    if (claimIfAbsent && MarkedBeforeTheClaim is { } marked) {
      Marker = marked;
    }
    return Task.FromResult(_check(bindingId, claimIfAbsent));
  }

  private BrokerMarkerCheck _check(Guid bindingId, bool claimIfAbsent) {
    Checks.Add((bindingId, claimIfAbsent));
    if (Unverifiable) {
      return BrokerMarkerCheck.Unverifiable;
    }
    if (Marker is null) {
      if (claimIfAbsent) {
        Marker = ClaimRaceWinner ?? bindingId;
        return Marker == bindingId ? BrokerMarkerCheck.Claimed : BrokerMarkerCheck.Foreign;
      }
      return BrokerMarkerCheck.Absent;
    }
    return Marker == bindingId ? BrokerMarkerCheck.Matches : BrokerMarkerCheck.Foreign;
  }

  public Task WriteAsync(Guid bindingId, CancellationToken cancellationToken) {
    Marker = bindingId;
    Writes.Add(bindingId);
    return Task.CompletedTask;
  }
}

/// <summary>An in-memory runtime store with history.</summary>
internal sealed class FakeOperatingStateStore : IOperatingStateStore {
  public PersistedOperatingState? Row { get; set; }
  public List<string> History { get; } = [];
  public Exception? FailRequest { get; set; }

  public Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Row);

  public Task<PersistedOperatingState> WriteAsync(string mode, Guid requestId, string reason, string actor, Guid? bindingId, CancellationToken cancellationToken) {
    if (FailRequest is { } failure) {
      throw failure;
    }
    // As the database function does: a runtime request keeps the fleet sequence and request, and clears an expiry.
    Row = new PersistedOperatingState(mode, reason, actor, (Row?.Sequence ?? 0) + 1, DateTimeOffset.UnixEpoch, bindingId, requestId) {
      FleetSequence = Row?.FleetSequence ?? 0,
      FleetRequestId = Row?.FleetRequestId,
    };
    History.Add($"Runtime:{mode}:{actor}");
    return Task.FromResult(Row);
  }

  public Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken) {
    var row = $"{source}:{fromMode}->{toMode}:{actor}";
    History.Add(row);
    foreach (var (fragment, signal) in _waits.ToList()) {
      if (row.Contains(fragment, StringComparison.Ordinal)) {
        signal.TrySetResult();
      }
    }
    return Task.CompletedTask;
  }

  private readonly List<(string Fragment, TaskCompletionSource Signal)> _waits = [];

  /// <summary>Completes when a history row containing <paramref name="fragment"/> is recorded.</summary>
  public Task WhenHistory(string fragment) {
    var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    _waits.Add((fragment, signal));
    return signal.Task;
  }

  /// <summary>A fleet request at least as new that another instance applied between this instance's check and its write.</summary>
  public long? RacedFleetSequence { get; set; }

  public Task<PersistedOperatingState?> WriteFleetAsync(
      Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, string mode, Guid? bindingId, CancellationToken cancellationToken) {
    var last = RacedFleetSequence ?? Row?.FleetSequence ?? 0;
    if (request.FleetSequence <= last) {
      return Task.FromResult<PersistedOperatingState?>(null);
    }
    Row = new PersistedOperatingState(mode, request.Reason, request.Actor, (Row?.Sequence ?? 0) + 1, DateTimeOffset.UnixEpoch, bindingId, request.RequestId) {
      Source = OperatingStateSource.Fleet,
      FleetSequence = request.FleetSequence,
      FleetRequestId = request.RequestId,
      ExpiresAt = request.ExpiresAt,
    };
    History.Add($"Fleet:{mode}:{request.Actor}");
    return Task.FromResult<PersistedOperatingState?>(Row);
  }
}

/// <summary>Collects every operating-mode event an engine emits.</summary>
internal sealed class CollectingSink : Whizbang.Core.OperatingMode.Fleet.IOperatingModeEventSink {
  public List<Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent> Events { get; } = [];
  public Exception? Failure { get; set; }

  private readonly List<(Func<List<Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent>, bool> Until, TaskCompletionSource Signal)> _waits = [];

  /// <summary>Completes once the events collected satisfy <paramref name="until"/>.</summary>
  public Task WhenAsync(Func<List<Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent>, bool> until) {
    var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    lock (Events) {
      if (until(Events)) {
        return Task.CompletedTask;
      }
      _waits.Add((until, signal));
    }
    return signal.Task;
  }

  public ValueTask OnEventAsync(Whizbang.Core.OperatingMode.Fleet.IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
    lock (Events) {
      Events.Add(operatingModeEvent);
      foreach (var wait in _waits.Where(w => w.Until(Events)).ToList()) {
        _waits.Remove(wait);
        wait.Signal.TrySetResult();
      }
    }
    return Failure is null ? ValueTask.CompletedTask : ValueTask.FromException(Failure);
  }

  public List<T> Of<T>() {
    lock (Events) {
      return [.. Events.OfType<T>()];
    }
  }
}

/// <summary>
/// A broker-less fleet: every request a member sends is delivered to every member, in the order sent, as the control
/// topic would deliver it.
/// </summary>
internal sealed class FakeFleet : Whizbang.Core.OperatingMode.Fleet.IOperatingModeControlChannel {
  public List<OperatingStateEngine> Members { get; } = [];
  public List<Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange> Sent { get; } = [];

  public async Task PublishAsync(Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, CancellationToken cancellationToken) {
    Sent.Add(request);
    foreach (var member in Members) {
      _ = await member.ApplyFleetRequestAsync(request, cancellationToken);
    }
  }
}

/// <summary>Writes every call it sees into a shared log, with the mode the state showed at that moment.</summary>
internal sealed class LoggingParticipant(string name, List<string> log, Func<IOperatingState> state, OperatingModeVote? vote = null, Exception? failure = null)
    : IOperatingModeParticipant {
  public List<OperatingStateTransition> Transitioned { get; } = [];

  public ValueTask<OperatingModeVote> OnTransitioningAsync(OperatingStateTransition transition, CancellationToken cancellationToken) {
    log.Add($"{name}.transitioning(visible={state().Mode})");
    if (failure is not null) {
      throw failure;
    }
    return ValueTask.FromResult(vote ?? OperatingModeVote.Go);
  }

  public ValueTask OnTransitionedAsync(OperatingStateTransition transition, CancellationToken cancellationToken) {
    log.Add($"{name}.transitioned(visible={state().Mode})");
    Transitioned.Add(transition);
    return ValueTask.CompletedTask;
  }
}

/// <summary>A Whizbang gate that logs when it applies.</summary>
internal sealed class LoggingGate(List<string> log, Exception? failure = null) : IOperatingModeGate {
  public Task ApplyAsync(OperatingStateSnapshot state, CancellationToken cancellationToken) {
    log.Add($"gate({state.Mode})");
    return failure is null ? Task.CompletedTask : Task.FromException(failure);
  }
}

/// <summary>An operating state that supplies only its snapshot; every reader member is the interface's default.</summary>
internal sealed class SnapshotOnlyState(OperatingStateSnapshot current) : IOperatingState {
  public OperatingStateSnapshot Current { get; } = current;
  public RunState RunState => RunState.Running;

  public event Action<OperatingStateSnapshot>? Changed {
    add { /* a fixed snapshot never transitions */ }
    remove { /* nothing was attached */ }
  }

  public IAsyncEnumerable<OperatingStateSnapshot> WatchAsync(CancellationToken cancellationToken = default) =>
    throw new NotSupportedException();

  public Task<OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

  public Task<OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException();
}

/// <summary>Builds an engine over fakes.</summary>
internal static class Engines {
  public static OperatingStateEngine Build(
      TestOptionsMonitor? options = null,
      IOperatingStateStore? store = null,
      EnvironmentFence? fence = null,
      IEnumerable<IOperatingModeParticipant>? participants = null,
      IEnumerable<IOperatingModeGate>? gates = null,
      IEnumerable<OperatingCapabilityDeclaration>? declarations = null,
      Whizbang.Core.Signals.ISignalBus? signalBus = null,
      Whizbang.Core.RunControl.WhizbangRunPermit? permit = null,
      TimeProvider? time = null,
      Microsoft.Extensions.Logging.ILogger<OperatingStateEngine>? logger = null,
      Whizbang.Core.OperatingMode.Fleet.IOperatingModeEventSink? sink = null,
      string service = "billing",
      Whizbang.Core.OperatingMode.Fleet.IOperatingModeControlChannel? channel = null,
      Whizbang.Core.OperatingMode.Fleet.IOperatingModeChangeAuthorizer? authorizer = null) =>
    new(options ?? TestOptionsMonitor.Of(), declarations ?? [], store, fence, participants ?? [],
      gates is null ? null : () => gates, signalBus is null ? null : () => signalBus, permit, time, logger, null) {
      EventSinks = sink is null ? null : () => [sink],
      Identity = () => new Whizbang.Core.OperatingMode.Fleet.OperatingModeIdentity(service, InstanceOf(service)),
      ControlChannel = channel is null ? null : () => channel,
      Authorizer = authorizer is null ? null : () => authorizer,
    };

  /// <summary>A fixed instance id per service name, so a test can name the instance it expects.</summary>
  public static Guid InstanceOf(string service) =>
    Whizbang.Core.ValueObjects.NameBasedGuid.V5(Guid.Parse("0b4a6f2e-1c37-4d58-9e60-7a8b9c0d1e2f"), service);

  public static PersistedOperatingState Row(string mode, long sequence, Guid? bindingId, string reason = "runtime request", string actor = "operator") =>
    new(mode, reason, actor, sequence, DateTimeOffset.UnixEpoch, bindingId, Guid.Parse("44444444-4444-4444-8444-444444444444"));

  public static EnvironmentFence Fence(FakeBindingStore store, FakeBrokerMarker? marker, string? environmentId = "env-a") =>
    new(store, marker, () => environmentId, new FakeTimeProvider(DateTimeOffset.UnixEpoch), "service/instance");
}
