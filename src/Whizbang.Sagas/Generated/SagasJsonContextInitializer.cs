// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

[assembly: WhizbangTurnkeyPackage(typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer))]

namespace Whizbang.Sagas.Generated;

/// <summary>
/// Auto-registration coordinator for Whizbang.Sagas's <see cref="SagasJsonContext"/>.
/// Mirrors the per-event registration pattern that
/// <c>Whizbang.Generators.MessageJsonContextGenerator</c> emits on the consumer
/// side — each event gets bare-type JsonTypeInfo (via <see cref="SagasJsonContext"/>),
/// envelope-wrapper JsonTypeInfo (via <see cref="SagasJsonContext"/>), wire-name
/// lookup (via <see cref="JsonContextRegistry.RegisterTypeName"/>), and polymorphic
/// dispatch registrations (via <see cref="JsonContextRegistry.RegisterDerivedType"/>).
/// Without all four layers a framework-published event can't round-trip through
/// the publish ↔ outbox ↔ transport ↔ consumer ↔ receptor pipeline.
/// </summary>
/// <remarks>
/// The wire-name lookup and polymorphic dispatch registrations come from <see cref="SagasMessageTypeCatalog"/>'s one list
/// (#3221), which this initializer also registers as the assembly's message-type catalog (#2766): a new framework message
/// type is added there and to <see cref="SagasJsonContext"/>, and nowhere else.
/// </remarks>
public static class SagasJsonContextInitializer {
  private const string SAGAS_ASSEMBLY = "Whizbang.Sagas";
  private static readonly InitializationGuard _guard = new(_register);

  /// <summary>
  /// Ensures <see cref="SagasJsonContext"/>, its type-name mappings, and <see cref="SagasMessageTypeCatalog"/>
  /// are registered with Whizbang's global registries. Safe to call multiple times; invoked automatically by
  /// consumer assemblies compiled with <c>Whizbang.Generators</c> via <see cref="WhizbangTurnkeyPackageAttribute"/>.
  /// </summary>
  public static void Register() => _guard.Run();

  // CA2255: Intentional use of ModuleInitializer in library code for AOT-compatible JSON context registration.
#pragma warning disable CA2255
  [ModuleInitializer]
#pragma warning restore CA2255
  public static void Initialize() => _guard.Run();

  // #3220: run by the guard, which counts it only once it finished, so a failure part way is run again by the next call.
  // The steps are ordered for that: the wire names (the step that touches every type, and a dictionary write per name)
  // first, then the two that append to a list and could otherwise be appended twice, each of which only refuses null.
  private static void _register() {
    // #3221: every framework message type's wire names come from the one list the catalog serves, so a type in the catalog
    // resolves on receive by construction (SagasMessageTypeCatalogTests fails when a declared type is not in it).
    foreach (var message in SagasMessageTypeCatalog.Messages) {
      message.RegisterWireNames(message.Entry);
    }

    // Register the JsonContext itself (carries bare + envelope JsonTypeInfo via the
    // [JsonSerializable] attributes on SagasJsonContext).
    JsonContextRegistry.RegisterContext(SagasJsonContext.Default);
    // #2766: the framework's own message types join the host's message-type catalog, as a generated assembly's do, so the
    // receive path derives their flags and the audit resolves them. Named by this assembly, which records no service facts
    // and so is part of every host's scope.
    ServiceRegistrationCallbacks.RegisterMessageTypeCatalog(SAGAS_ASSEMBLY, static services =>
      services.AddSingleton<IMessageTypeCatalog>(SagasMessageTypeCatalog.Instance));
  }

  /// <summary>
  /// Wire-name lookup + polymorphic dispatch registration for a single framework message type, from its catalog entry.
  /// Mirrors the per-message block <c>MessageJsonContextGenerator</c> emits for consumer messages.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Wire-name lookup: every <c>GetTypeInfoByName</c> call site
  /// (<c>Dispatcher._serializeToJsonEnvelope</c>, <c>TransportConsumerWorker.PublishBulk</c>,
  /// <c>ServiceBusConsumerWorker</c>, <c>JsonLifecycleMessageDeserializer</c>,
  /// <c>EnvelopeSerializer</c>, <c>BodyClaimRehydrator</c>) and the type binder pass an assembly-qualified type name; the
  /// registry strips Version/Culture/PublicKeyToken via <c>EventTypeMatchingHelper.NormalizeTypeName</c>, so the short
  /// "Full.Name, Asm" form matches every variant. The bare type and its <c>MessageEnvelope&lt;T&gt;</c> are both
  /// registered (#3206: a receiver resolves the envelope by name), and each former name in both forms, so a message sent
  /// under a name the type had before a rename still resolves.
  /// </para>
  /// <para>
  /// Polymorphic dispatch: <c>GetPolymorphicTypeInfo&lt;TBase&gt;</c> builds a
  /// <c>JsonTypeInfo&lt;TBase&gt;</c> that knows about each registered derived type as a
  /// polymorphic alternative, required for reads of <c>MessageEnvelope&lt;IEvent&gt;</c>, <c>MessageEnvelope&lt;ICommand&gt;</c>
  /// or <c>MessageEnvelope&lt;IMessage&gt;</c>. The discriminator matches the consumer-side generator convention (the full
  /// type name, no assembly).
  /// </para>
  /// </remarks>
  /// <typeparam name="TMessage">The framework message type.</typeparam>
  /// <typeparam name="TKind">Its kind's interface: <see cref="IEvent"/> or <see cref="ICommand"/>.</typeparam>
  /// <param name="entry">The type's catalog entry.</param>
  internal static void RegisterWireNames<TMessage, TKind>(MessageTypeCatalogEntry entry)
      where TMessage : class, TKind where TKind : class, IMessage {
    JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(typeof(TMessage)), typeof(TMessage), SagasJsonContext.Default);
    JsonContextRegistry.RegisterTypeName(
      TypeNameFormatter.Format(typeof(MessageEnvelope<TMessage>)), typeof(MessageEnvelope<TMessage>), SagasJsonContext.Default);
    foreach (var formerName in entry.FormerNames) {
      var normalizedFormerName = EventTypeMatchingHelper.NormalizeTypeName(_qualified(formerName));
      JsonContextRegistry.RegisterTypeName(normalizedFormerName, typeof(TMessage), SagasJsonContext.Default);
      JsonContextRegistry.RegisterTypeName(
        EnvelopeTypeNameHelper.Format(normalizedFormerName), typeof(MessageEnvelope<TMessage>), SagasJsonContext.Default);
    }
    JsonContextRegistry.RegisterDerivedType<TKind, TMessage>(entry.ClrTypeName);
    JsonContextRegistry.RegisterDerivedType<IMessage, TMessage>(entry.ClrTypeName);
  }

  // A catalog former name without an assembly is a name the type had in this assembly, as in the pinned-type ledger.
  private static string _qualified(string formerName) =>
    formerName.Contains(',', StringComparison.Ordinal) ? formerName : $"{formerName}, {SAGAS_ASSEMBLY}";
}
