// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The external-effect decorators the source generator wrote for this process (#2714), one per interface an
/// <see cref="ExternalEffectServiceCollectionExtensions.AddExternalEffect{TService}"/> call names. Generated code
/// registers them at module initialization; nothing is proxied at runtime.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#add-external-effect</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectDecoratorTests.cs</tests>
public static class ExternalEffectDecorators {
  private static readonly ConcurrentDictionary<Type, Delegate> _factories = new();

  /// <summary>Registers the decorator of <typeparamref name="TService"/>. Generated code calls it.</summary>
  /// <typeparam name="TService">The interface.</typeparam>
  /// <param name="factory">Builds the decorator around an instance: (inner, gate, capability).</param>
  public static void Register<TService>(Func<TService, IExternalEffectGate, string, TService> factory) where TService : class {
    ArgumentNullException.ThrowIfNull(factory);
    _factories[typeof(TService)] = factory;
  }

  /// <summary>Whether a decorator of <typeparamref name="TService"/> was generated.</summary>
  /// <typeparam name="TService">The interface.</typeparam>
  /// <returns>Whether it can be decorated.</returns>
  public static bool IsRegistered<TService>() where TService : class => _factories.ContainsKey(typeof(TService));

  /// <summary>The decorator of <paramref name="inner"/>: every call goes through <paramref name="gate"/> under <paramref name="capability"/>.</summary>
  /// <typeparam name="TService">The interface.</typeparam>
  /// <param name="inner">The instance it decorates.</param>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <returns>The decorator.</returns>
  /// <exception cref="InvalidOperationException">No decorator of <typeparamref name="TService"/> was generated.</exception>
  public static TService Create<TService>(TService inner, IExternalEffectGate gate, string capability) where TService : class {
    ArgumentNullException.ThrowIfNull(inner);
    ArgumentNullException.ThrowIfNull(gate);
    return _factories.TryGetValue(typeof(TService), out var factory)
      ? ((Func<TService, IExternalEffectGate, string, TService>)factory)(inner, gate, capability)
      : throw new InvalidOperationException(_notGenerated(typeof(TService)));
  }

  internal static string _notGenerated(Type service) =>
    "No external-effect decorator was generated for " + TypeNameFormatter.ForLog(service)
    + ": AddExternalEffect<T> needs Whizbang.Generators in the project that calls it, and T must be an interface.";

  /// <summary>Runs a call returning <see cref="Task"/> through the gate. Generated decorators call it.</summary>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  /// <param name="cancellationToken">The call's own token, when it has one.</param>
  /// <returns>A task that completes when the call has run, or was suppressed.</returns>
  public static async Task RunTaskAsync(IExternalEffectGate gate, string capability, string target, Func<Task> call, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(gate);
    _ = await gate.RunAsync(capability, target, _ => call(), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs a call returning <see cref="Task{T}"/> through the gate; a suppressed call returns default.</summary>
  /// <typeparam name="T">The call's result.</typeparam>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  /// <param name="cancellationToken">The call's own token, when it has one.</param>
  /// <returns>The call's result, or default.</returns>
  public static async Task<T> RunTaskAsync<T>(IExternalEffectGate gate, string capability, string target, Func<Task<T>> call, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(gate);
    return (await gate.RunAsync(capability, target, _ => call(), cancellationToken).ConfigureAwait(false)).Value!;
  }

  /// <summary>Runs a call returning <see cref="ValueTask"/> through the gate.</summary>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  /// <param name="cancellationToken">The call's own token, when it has one.</param>
  /// <returns>A task that completes when the call has run, or was suppressed.</returns>
  public static async ValueTask RunValueTaskAsync(IExternalEffectGate gate, string capability, string target, Func<ValueTask> call, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(gate);
    _ = await gate.RunAsync(capability, target, _ => call().AsTask(), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs a call returning <see cref="ValueTask{T}"/> through the gate; a suppressed call returns default.</summary>
  /// <typeparam name="T">The call's result.</typeparam>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  /// <param name="cancellationToken">The call's own token, when it has one.</param>
  /// <returns>The call's result, or default.</returns>
  public static async ValueTask<T> RunValueTaskAsync<T>(IExternalEffectGate gate, string capability, string target, Func<ValueTask<T>> call, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(gate);
    return (await gate.RunAsync(capability, target, _ => call().AsTask(), cancellationToken).ConfigureAwait(false)).Value!;
  }

  /// <summary>Runs a synchronous call through the gate.</summary>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  public static void Run(IExternalEffectGate gate, string capability, string target, Action call) {
    ArgumentNullException.ThrowIfNull(gate);
    ArgumentNullException.ThrowIfNull(call);
    _ = gate.Run<object?>(capability, target, () => {
      call();
      return null;
    });
  }

  /// <summary>Runs a synchronous call with a result through the gate; a suppressed call returns default.</summary>
  /// <typeparam name="T">The call's result.</typeparam>
  /// <param name="gate">The gate.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="target">The member called.</param>
  /// <param name="call">The call on the decorated instance.</param>
  /// <returns>The call's result, or default.</returns>
  public static T Run<T>(IExternalEffectGate gate, string capability, string target, Func<T> call) {
    ArgumentNullException.ThrowIfNull(gate);
    return gate.Run(capability, target, call).Value!;
  }
}

/// <summary>A service registered behind the external-effect gate, for the guard test (#2714).</summary>
/// <param name="ServiceType">The service.</param>
/// <param name="Capability">The capability its calls need.</param>
/// <docs>operations/operating-mode/app-hooks#guard-test</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectDecoratorTests.cs</tests>
public sealed record ExternalEffectRegistration(Type ServiceType, string Capability);

/// <summary>DI wiring for the application hooks of the operating state (#2714).</summary>
/// <docs>operations/operating-mode/app-hooks</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/ExternalEffectDecoratorTests.cs</tests>
public static class ExternalEffectServiceCollectionExtensions {
  /// <summary>
  /// Routes every call on <typeparamref name="TService"/> through the external-effect gate under
  /// <paramref name="capability"/>, with a decorator the source generator writes at compile time. Register the service
  /// first; the decorator wraps that registration, with its lifetime. Under Suppress a call returning a task completes
  /// and a call returning a value returns default; under Hold or Deny it throws.
  /// </summary>
  /// <typeparam name="TService">The interface to gate.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <param name="capability">The capability every call needs.</param>
  /// <returns>The same collection.</returns>
  /// <exception cref="InvalidOperationException">
  /// <typeparamref name="TService"/> is not registered, or no decorator was generated for it.
  /// </exception>
  public static IServiceCollection AddExternalEffect<TService>(this IServiceCollection services, string capability) where TService : class {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    if (!ExternalEffectDecorators.IsRegistered<TService>()) {
      throw new InvalidOperationException(ExternalEffectDecorators._notGenerated(typeof(TService)));
    }
    var index = _lastIndexOf(services, typeof(TService));
    if (index < 0) {
      throw new InvalidOperationException(
        "Register " + TypeNameFormatter.ForLog(typeof(TService)) + " before AddExternalEffect, which wraps that registration.");
    }
    // The original registration moves under a key of its own, so the container still builds the instance it decorates.
    var original = services[index];
    var key = new ExternalEffectRegistration(typeof(TService), capability);
    services[index] = _keyed(original, key);
    services.Add(ServiceDescriptor.Describe(typeof(TService),
      sp => ExternalEffectDecorators.Create(sp.GetRequiredKeyedService<TService>(key), sp.GetRequiredService<IExternalEffectGate>(), capability),
      original.Lifetime));
    services.AddSingleton(key);
    return services.AddWhizbangOperatingState();
  }

  /// <summary>
  /// Registers the application's substitute for <paramref name="capability"/>: under Substitute it runs in place of
  /// every gated effect of the capability.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="capability">The capability.</param>
  /// <param name="substitute">Runs in place of the effect: (target, token) to the caller's result.</param>
  /// <returns>The same collection.</returns>
  public static IServiceCollection AddExternalEffectSubstitute(
      this IServiceCollection services, string capability, Func<string, CancellationToken, Task<object?>> substitute) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    ArgumentNullException.ThrowIfNull(substitute);
    services.AddSingleton<IExternalEffectSubstitute>(new DelegateSubstitute(capability, substitute));
    return services.AddWhizbangOperatingState();
  }

  private static int _lastIndexOf(IServiceCollection services, Type serviceType) {
    for (var i = services.Count - 1; i >= 0; i--) {
      if (services[i].ServiceType == serviceType && !services[i].IsKeyedService) {
        return i;
      }
    }
    return -1;
  }

  private static ServiceDescriptor _keyed(ServiceDescriptor original, object key) {
    if (original.ImplementationInstance is { } instance) {
      return new ServiceDescriptor(original.ServiceType, key, instance);
    }
    if (original.ImplementationFactory is { } factory) {
      return new ServiceDescriptor(original.ServiceType, key, (sp, _) => factory(sp), original.Lifetime);
    }
    return new ServiceDescriptor(original.ServiceType, key, original.ImplementationType!, original.Lifetime);
  }

  private sealed class DelegateSubstitute(string capability, Func<string, CancellationToken, Task<object?>> run) : IExternalEffectSubstitute {
    public string Capability { get; } = capability;

    public Task<object?> RunAsync(string target, CancellationToken cancellationToken) => run(target, cancellationToken);
  }
}
