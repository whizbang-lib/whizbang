// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Registry that provides receptor information for AOT-compatible invocation.
/// Source-generated implementations provide compile-time lookup tables for all discovered receptors,
/// plus runtime registration support for integration test synchronization.
/// </summary>
/// <remarks>
/// <para>
/// The source generator categorizes receptors at compile time:
/// </para>
/// <list type="bullet">
/// <item><description>Receptors WITH [FireAt(X)] are registered at stage X only</description></item>
/// <item><description>Receptors WITHOUT [FireAt] are registered at LocalImmediateInline and PostInboxDetached, never at an outbox stage</description></item>
/// </list>
/// <para>
/// A schedule occurrence with no destination is the one message a receptor WITHOUT [FireAt] receives from the outbox
/// drain: the drain's hand-off is that occurrence's only delivery, so it runs the receptors registered at both default
/// stages as well as those at PreOutboxInline, each once (#3398).
/// </para>
/// <para>
/// Runtime registration via <see cref="Register{TMessage}(IReceptor{TMessage}, LifecycleStage)"/> wires the
/// framework's own receptors for its own message types, which the generator cannot see, and lets
/// integration tests register receptors after hosts start. A runtime registration at
/// <see cref="LifecycleStage.LocalImmediateInline"/> is the message's local handler when no generated receptor
/// exists; one at <see cref="LifecycleStage.LocalImmediateDetached"/> is a hook started after the handler (#1392). Runtime-registered receptors
/// are invoked through the same <see cref="IReceptorInvoker"/> pipeline as compile-time receptors,
/// ensuring full security context propagation and event cascading.
/// </para>
/// </remarks>
/// <docs>fundamentals/receptors/lifecycle-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorRegistryRuntimeRegistrationTests.cs:Register_VoidReceptor_IsReturnedByGetReceptorsForAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorRegistryRuntimeRegistrationTests.cs:Unregister_VoidReceptor_RemovesFromRegistryAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WhizbangReceptorRegistryQueryAdapterTests.cs:GeneratedRegistry_RuntimeRegister_AnswersHasRuntimeConsumerForAsync</tests>
public interface IReceptorRegistry {
  /// <summary>
  /// Gets all receptors registered to handle the specified message type at the specified lifecycle stage.
  /// Returns compile-time entries concatenated with any runtime-registered entries.
  /// Returns empty collection if no receptors are registered for the type/stage combination.
  /// </summary>
  /// <param name="messageType">The message type to query.</param>
  /// <param name="stage">The lifecycle stage to query.</param>
  /// <returns>Collection of receptor information for AOT-compatible invocation.</returns>
  IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage);

  /// <summary>
  /// The receptors registered at runtime for an interface or base type of <paramref name="messageType"/>
  /// (not the type itself) at <paramref name="stage"/>: the ones a mediator hands a message with no receptor
  /// of its own (#1418). Empty by default, for a registry that predates it.
  /// </summary>
  /// <param name="messageType">The message's runtime type.</param>
  /// <param name="stage">The lifecycle stage to query.</param>
  /// <returns>The runtime receptors declared for a type <paramref name="messageType"/> is assignable to.</returns>
  /// <docs>fundamentals/dispatcher/message-cascade#mediator-lookup</docs>
  IReadOnlyList<ReceptorInfo> GetRuntimeReceptorsForBaseTypesOf(Type messageType, LifecycleStage stage) => [];

  /// <summary>
  /// Registers a void receptor at a specific lifecycle stage for runtime invocation.
  /// Primarily used in integration tests for deterministic synchronization.
  /// </summary>
  /// <typeparam name="TMessage">The message type to register for.</typeparam>
  /// <param name="receptor">The receptor instance to invoke.</param>
  /// <param name="stage">The lifecycle stage at which to invoke the receptor.</param>
  /// <remarks>
  /// <para>
  /// <strong>AOT-compatible:</strong> Generic parameters are known at call-site compile time.
  /// Pattern matching and <c>GetType().Name</c> are AOT-safe operations.
  /// </para>
  /// <para>
  /// Runtime-registered receptors flow through <see cref="IReceptorInvoker"/> which provides
  /// full security context, event cascading, and trace correlation.
  /// </para>
  /// </remarks>
  /// <docs>operations/testing/lifecycle-synchronization</docs>
  void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage;

  /// <summary>
  /// Registers a response receptor at a specific lifecycle stage for runtime invocation.
  /// Enables event cascading from runtime-registered receptors.
  /// </summary>
  /// <typeparam name="TMessage">The message type to register for.</typeparam>
  /// <typeparam name="TResponse">The response type the receptor returns.</typeparam>
  /// <param name="receptor">The receptor instance to invoke.</param>
  /// <param name="stage">The lifecycle stage at which to invoke the receptor.</param>
  /// <docs>operations/testing/lifecycle-synchronization</docs>
  void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage;

  /// <summary>
  /// Registers a void receptor at a lifecycle stage and states its long-running declaration (#3427): what
  /// <see cref="LongRunningAttribute"/> says on a compiled receptor, for a receptor the generator cannot see (the
  /// framework's own, registered at startup). The declaration is carried on the entry's
  /// <see cref="ReceptorInfo.LongRunning"/>.
  /// </summary>
  /// <remarks>
  /// The default registers the receptor without the declaration, for a registry written before it existed: the
  /// receptor then runs under the default renewal cap. The source-generated registry and
  /// <see cref="CompositeReceptorRegistry"/> carry it.
  /// </remarks>
  /// <typeparam name="TMessage">The message type to register for.</typeparam>
  /// <param name="receptor">The receptor instance to invoke.</param>
  /// <param name="stage">The lifecycle stage at which to invoke the receptor.</param>
  /// <param name="longRunning">The receptor's declaration.</param>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorRegistryLongRunningRegistrationTests.cs</tests>
  void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage =>
    Register(receptor, stage);

  /// <summary>
  /// Registers a response receptor at a lifecycle stage and states its long-running declaration (#3427), as
  /// <see cref="Register{TMessage}(IReceptor{TMessage}, LifecycleStage, LongRunningDeclaration)"/> does for a void one.
  /// </summary>
  /// <typeparam name="TMessage">The message type to register for.</typeparam>
  /// <typeparam name="TResponse">The response type the receptor returns.</typeparam>
  /// <param name="receptor">The receptor instance to invoke.</param>
  /// <param name="stage">The lifecycle stage at which to invoke the receptor.</param>
  /// <param name="longRunning">The receptor's declaration.</param>
  /// <docs>fundamentals/receptors/long-running-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorRegistryLongRunningRegistrationTests.cs</tests>
  void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage, LongRunningDeclaration longRunning) where TMessage : IMessage =>
    Register(receptor, stage);

  /// <summary>
  /// True when a RUNTIME-registered receptor consumes the given CLR type name (the storage form
  /// <c>TypeNameFormatter.Format</c> writes, or a bare FullName). The receive/inbox discard gates
  /// consult this alongside the source-generated tables — runtime-registered control-plane
  /// receptors (integrity checkpoints/manifests, rebuild commands) are otherwise invisible to
  /// them and their messages get silently discarded as "no consumer". Default: false (registries
  /// without runtime registration support change nothing).
  /// </summary>
  /// <param name="clrTypeName">The payload CLR type name as carried on the wire/rows.</param>
  /// <docs>extending/internals/message-discard-policy</docs>
  bool HasRuntimeConsumerFor(string clrTypeName) => false;

  /// <summary>
  /// Unregisters a previously registered void receptor.
  /// </summary>
  /// <typeparam name="TMessage">The message type to unregister from.</typeparam>
  /// <param name="receptor">The receptor instance to remove.</param>
  /// <param name="stage">The lifecycle stage from which to remove the receptor.</param>
  /// <returns>True if the receptor was found and removed; false otherwise.</returns>
  bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage;

  /// <summary>
  /// Unregisters a previously registered response receptor.
  /// </summary>
  /// <typeparam name="TMessage">The message type to unregister from.</typeparam>
  /// <typeparam name="TResponse">The response type the receptor returns.</typeparam>
  /// <param name="receptor">The receptor instance to remove.</param>
  /// <param name="stage">The lifecycle stage from which to remove the receptor.</param>
  /// <returns>True if the receptor was found and removed; false otherwise.</returns>
  bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage;

  /// <summary>
  /// True if any runtime-registered receptor exists for the given message-type string at any
  /// lifecycle stage. Lets compile-time gates (the receive-boundary no-consumer gate, lifecycle
  /// short-circuits) honor runtime registrations without requiring a <see cref="Type"/> at
  /// the call site — the gates only have an envelope-type string before deserialization.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Default implementation returns <c>false</c>: test doubles and stub registries that
  /// don't care about this path keep working. The source-generated
  /// <c>GeneratedReceptorRegistry</c> overrides with a real lookup that normalizes the
  /// runtime registry's <see cref="Type"/> keys to strings and compares.
  /// </para>
  /// <para>
  /// "Any stage" semantics: the no-consumer gate wants to know whether <em>anything</em> on this
  /// service will react to the message type. Per-stage runtime checks live alongside the
  /// per-stage compile-time <c>HasReceptors</c> on <see cref="IReceptorRegistryQuery"/>.
  /// </para>
  /// </remarks>
  /// <param name="messageType">Message-type string, typically from
  /// <c>EnvelopeTypeNameHelper.ExtractInnerTypeName</c>. May be assembly-qualified or
  /// FullName-only; the implementation normalizes.</param>
  bool HasAnyRuntimeReceptors(string messageType) => false;

  /// <summary>
  /// The message types runtime-registered receptors are registered for, at any lifecycle stage: the list form of
  /// <see cref="HasAnyRuntimeReceptors"/>, so the consumer directory can advertise them (#2847). A type stays listed
  /// once registered, as it stays answered by <see cref="HasAnyRuntimeReceptors"/>. Default: none.
  /// </summary>
  /// <returns>The runtime-registered message types.</returns>
  /// <docs>messaging/addressed-delivery#runtime-registrations</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Messaging/RuntimeRegistrationEnumerationTests.cs</tests>
  IReadOnlyCollection<Type> GetRuntimeMessageTypes() => [];

  /// <summary>
  /// Raised after a runtime receptor is registered or unregistered, so the consumer directory advertises the change
  /// (#2847). Default: never raised.
  /// </summary>
  /// <docs>messaging/addressed-delivery#runtime-registrations</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Messaging/RuntimeRegistrationEnumerationTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Bug", "S3237:\"value\" contextual keyword should be used", Justification = "The default implementation never raises the event, so there is nothing to attach the handler to.")]
  event Action? RuntimeRegistrationsChanged {
    add { /* a registry without runtime registrations never changes */ }
    remove { /* nothing was attached */ }
  }

  /// <summary>
  /// The ids of the receptors compiled into this registry (each <see cref="ReceptorInfo.ReceptorId"/> once).
  /// </summary>
  /// <remarks>
  /// The startup report of a receptor two assemblies both declare reads these (#2197, #2201). Default: none, for
  /// registries with no compiled receptors; the source-generated registry lists its own.
  /// </remarks>
  /// <returns>The ids; empty when nothing is compiled in.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Messaging/ReceptorRegistryContributionTests.cs:TheGeneratedRegistry_ListsTheReceptorsCompiledIntoItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Messaging/ReceptorRegistryContributionTests.cs:AnImplementationWithoutCompiledReceptors_ListsNoneAsync</tests>
  IReadOnlyCollection<string> GetCompiledReceptorIds() => [];
}

/// <summary>
/// The registry registered when no generated registry is present. Lookups report no receptors;
/// runtime registration is refused loudly, because a receptor added to an empty registry that
/// nothing dispatches from would be silently dropped, and that is the one outcome this fallback
/// must never produce.
/// </summary>
/// <docs>fundamentals/receptors/lifecycle-receptors</docs>
public sealed class NullReceptorRegistry : IReceptorRegistry, INullDefault {
  private const string NO_REGISTRY =
    "No receptor registry is registered. The source generator emits one for any assembly that declares receptors; "
    + "reference that assembly from the host, or register an IReceptorRegistry explicitly.";
  /// <summary>The shared instance; the type carries no state.</summary>
  public static NullReceptorRegistry Instance { get; } = new();
  private NullReceptorRegistry() { }
  /// <inheritdoc />
  public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
  /// <inheritdoc />
  public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage
    => throw new InvalidOperationException(NO_REGISTRY);
  /// <inheritdoc />
  public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage
    => throw new InvalidOperationException(NO_REGISTRY);
  /// <inheritdoc />
  public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  /// <inheritdoc />
  public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
}
