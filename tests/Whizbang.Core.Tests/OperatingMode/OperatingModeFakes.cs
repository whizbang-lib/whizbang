// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.OperatingMode;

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

  public Task<EnvironmentBinding?> ReadBindingAsync(CancellationToken cancellationToken) {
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

  public Task<BrokerMarkerCheck> CheckAsync(Guid bindingId, bool claimIfAbsent, CancellationToken cancellationToken) {
    Checks.Add((bindingId, claimIfAbsent));
    if (Unverifiable) {
      return Task.FromResult(BrokerMarkerCheck.Unverifiable);
    }
    if (Marker is null) {
      if (claimIfAbsent) {
        Marker = bindingId;
        return Task.FromResult(BrokerMarkerCheck.Claimed);
      }
      return Task.FromResult(BrokerMarkerCheck.Absent);
    }
    return Task.FromResult(Marker == bindingId ? BrokerMarkerCheck.Matches : BrokerMarkerCheck.Foreign);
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
    Row = new PersistedOperatingState(mode, reason, actor, (Row?.Sequence ?? 0) + 1, DateTimeOffset.UnixEpoch, bindingId, requestId);
    History.Add($"Runtime:{mode}:{actor}");
    return Task.FromResult(Row);
  }

  public Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken) {
    History.Add($"{source}:{fromMode}->{toMode}:{actor}");
    return Task.CompletedTask;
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
      Microsoft.Extensions.Logging.ILogger<OperatingStateEngine>? logger = null) =>
    new(options ?? TestOptionsMonitor.Of(), declarations ?? [], store, fence, participants ?? [],
      gates is null ? null : () => gates, signalBus is null ? null : () => signalBus, permit, time, logger);

  public static PersistedOperatingState Row(string mode, long sequence, Guid? bindingId, string reason = "runtime request", string actor = "operator") =>
    new(mode, reason, actor, sequence, DateTimeOffset.UnixEpoch, bindingId, Guid.Parse("44444444-4444-4444-8444-444444444444"));

  public static EnvironmentFence Fence(FakeBindingStore store, FakeBrokerMarker? marker, string? environmentId = "env-a") =>
    new(store, marker, () => environmentId, new FakeTimeProvider(DateTimeOffset.UnixEpoch), "service/instance");
}
