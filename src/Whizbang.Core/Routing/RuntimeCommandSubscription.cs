// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Routing;

/// <summary>
/// A command this host handles through a receptor registered at startup rather than one the source generator
/// discovered, declared so the host's inbox subscribes to the command all the same.
/// </summary>
/// <remarks>
/// <para>
/// The command-twin of <see cref="IRuntimeEventSubscription"/>. A host's inbox subscriptions are derived from the
/// commands its generated receptors handle (<see cref="IReceptorRegistryQuery.GetHandledMessages"/>). A command handled
/// only by a receptor a library registers at startup, through <c>IReceptorRegistry.Register</c>, is invisible to that
/// enumeration: the command is sent, routed to its namespace's inbox, and nothing on this host ever receives it.
/// </para>
/// <para>
/// Each declared command joins the handled-message enumeration the inbox strategy and the topology manifest read, as a
/// command handled by a generated receptor would, so it is subscribed exactly as that receptor's command is.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeCommandSubscriptionTests.cs:WithRuntimeCommands_AddsEachDeclaredCommandAsAHandledCommand_OnceAsync</tests>
public interface IRuntimeCommandSubscription {
  /// <summary>The handled command type.</summary>
  Type CommandType { get; }
}

/// <summary>The declaration for one command type, closed over it so the container keeps one per command.</summary>
/// <typeparam name="TCommand">The handled command type.</typeparam>
/// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeCommandSubscriptionTests.cs:AddRuntimeCommandSubscription_CalledTwiceForOneCommand_RegistersItOnceAsync</tests>
public sealed class RuntimeCommandSubscription<TCommand> : IRuntimeCommandSubscription where TCommand : ICommand {
  /// <inheritdoc />
  public Type CommandType => typeof(TCommand);
}

/// <summary>Registration and use of <see cref="IRuntimeCommandSubscription"/>.</summary>
/// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
public static class RuntimeCommandSubscriptionExtensions {
  /// <summary>
  /// Declares that this host handles <typeparamref name="TCommand"/> through a receptor it registers at startup, so its
  /// inbox subscribes to the command as it would for a generated receptor. Idempotent.
  /// </summary>
  /// <typeparam name="TCommand">The handled command type.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same service collection.</returns>
  /// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeCommandSubscriptionTests.cs:AddRuntimeCommandSubscription_CalledTwiceForOneCommand_RegistersItOnceAsync</tests>
  public static IServiceCollection AddRuntimeCommandSubscription<TCommand>(this IServiceCollection services) where TCommand : ICommand {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IRuntimeCommandSubscription>(new RuntimeCommandSubscription<TCommand>()));
    return services;
  }

  /// <summary>
  /// The handled-message enumeration with each declared command added as a handled command, unless a generated receptor
  /// already handles it.
  /// </summary>
  /// <param name="handled">What the generated receptors handle.</param>
  /// <param name="runtimeCommands">The commands handled by receptors registered at startup.</param>
  /// <returns>The enumeration the inbox subscriptions are derived from.</returns>
  /// <docs>fundamentals/dispatcher/routing#runtime-command-subscriptions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/RuntimeCommandSubscriptionTests.cs:WithRuntimeCommands_AddsEachDeclaredCommandAsAHandledCommand_OnceAsync</tests>
  public static IReadOnlyList<HandledMessageInfo> WithRuntimeCommands(
      IReadOnlyList<HandledMessageInfo> handled, IEnumerable<IRuntimeCommandSubscription> runtimeCommands) {
    ArgumentNullException.ThrowIfNull(handled);
    ArgumentNullException.ThrowIfNull(runtimeCommands);
    var merged = new List<HandledMessageInfo>(handled);
    foreach (var commandType in runtimeCommands.Select(command => command.CommandType)) {
      var name = Generated.WhizbangReceptorRegistryQuery.NormalizeTypeName(TypeNameFormatter.Format(commandType));
      if (!merged.Exists(h => string.Equals(h.MessageTypeName, name, StringComparison.Ordinal))) {
        merged.Add(new HandledMessageInfo(name, Whizbang.Contracts.TransportNames.TopicEntity(TypeNameFormatter.NamespaceOf(commandType)!), MessageKind.Command));
      }
    }
    return merged;
  }
}
