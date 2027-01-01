// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.SystemEvents;

namespace Whizbang.Sagas.Tests.Generated;

/// <summary>
/// Every message the saga framework publishes is in the message-type catalog of a host that loads it (#2766), with no
/// application step: <c>Whizbang.Sagas</c> is compiled with the framework-package build of the message generators (#3248),
/// so its catalog is generated and registered by its own module initializer, and this guard fails when a message type in
/// the assembly is missing from it or described differently from its declaration. Without an entry the receive path cannot derive a framework event's flags, and under
/// the OptIn audit mode its events are not audited because the type cannot be resolved.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <code-under-test>src/Whizbang.Sagas/Whizbang.Sagas.csproj</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagasMessageTypeCatalogTests {
  // Every public, concrete, non-generic message type the assembly declares: what a generator would catalog.
  private static IEnumerable<Type> _frameworkMessageTypes() =>
    typeof(SagaClosedEvent).Assembly.GetExportedTypes()
      .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && typeof(IMessage).IsAssignableFrom(t))
      .OrderBy(TypeNameFormatter.FormatClrTypeName, StringComparer.Ordinal);

  // The catalog the host serves: the union every loaded assembly's registration contributes to.
  private static IMessageTypeCatalog _hostCatalog() {
    var services = new ServiceCollection();
    ServiceRegistrationCallbacks.MessageTypeCatalog!(services);
    return services.BuildServiceProvider().GetRequiredService<IMessageTypeCatalog>();
  }

  /// <summary>The guard: each framework message type is in the host's catalog, described as it is declared.</summary>
  [Test]
  public async Task EveryMessageTypeTheSagaFrameworkDeclares_IsInTheHostsCatalog_AsItIsDeclaredAsync() {
    var catalog = _hostCatalog().GetAll();
    var types = _frameworkMessageTypes().ToList();
    await Assert.That(types).Contains(typeof(SagaClosedEvent)).Because("the control: the scan finds the framework's own events");

    foreach (var type in types) {
      var entry = catalog.SingleOrDefault(e => e.Type == type);
      await Assert.That(entry).IsNotNull()
        .Because($"{TypeNameFormatter.FormatClrTypeName(type)} is published by the framework, so a host must find it in its catalog");
      await Assert.That(entry!.ClrTypeName).IsEqualTo(TypeNameFormatter.FormatClrTypeName(type));
      await Assert.That(entry.Kind).IsEqualTo(typeof(ICommand).IsAssignableFrom(type) ? "command" : "event");
      await Assert.That(entry.PinnedId).IsEqualTo(type.GetCustomAttribute<PinnedIdAttribute>()?.Id);
      await Assert.That(entry.Ephemeral).IsEqualTo(_declaredEphemeral(type))
        .Because($"{TypeNameFormatter.FormatClrTypeName(type)}'s ephemeral mode decides whether the receive path reaps it");
    }
  }

  /// <summary>
  /// The catalog is the one the build generates (#3248), not a list kept by hand: every entry carries the fingerprint
  /// hashes only the generator computes, so the type-definition reconciler covers the framework's types too.
  /// </summary>
  [Test]
  public async Task EveryFrameworkMessageEntry_CarriesItsDefinitionFingerprint_AsTheGeneratedCatalogDoesAsync() {
    var catalog = _hostCatalog().GetAll();
    var entries = _frameworkMessageTypes().Select(type => catalog.Single(e => e.Type == type)).ToList();
    await Assert.That(entries).IsNotEmpty().Because("the control: the scan finds the framework's own events");

    foreach (var entry in entries) {
      await Assert.That(entry.SchemaHash).IsNotNull().And.IsNotEmpty()
        .Because($"{entry.ClrTypeName} is cataloged by the build, which hashes its schema");
      await Assert.That(entry.SettingsHash).IsNotNull().And.IsNotEmpty()
        .Because($"{entry.ClrTypeName} is cataloged by the build, which hashes its settings");
    }
  }

  /// <summary>
  /// Whizbang.Sagas is compiled with the framework-package generators (#3248): its catalog and JSON context are
  /// generated, and nothing that composes a host is, since a framework package is not a service.
  /// </summary>
  [Test]
  public async Task TheSagasAssembly_GeneratesItsMessageRegistration_AndNothingThatComposesAHostAsync() {
    var assembly = typeof(SagaClosedEvent).Assembly;

    await Assert.That(assembly.GetType("Whizbang.Sagas.Generated.GeneratedMessageTypeCatalog")).IsNotNull()
      .Because("the catalog is generated at build time");
    await Assert.That(assembly.GetType("Whizbang.Sagas.Generated.MessageJsonContext")).IsNotNull()
      .Because("the JSON metadata and wire names are generated at build time");
    await Assert.That(assembly.GetType("Whizbang.Sagas.Generated.DispatcherRegistrations")).IsNull()
      .Because("a dispatcher registered from a framework package would join every host's dispatcher");
    await Assert.That(assembly.GetType("Whizbang.Sagas.Generated.ServiceRegistrations")).IsNull()
      .Because("lens and perspective registrations belong to a service");
    await Assert.That(assembly.GetCustomAttributes(typeof(WhizbangServiceAssemblyAttribute), inherit: false)).IsEmpty()
      .Because("recording service facts would change which assemblies make up a host's service");
  }

  /// <summary>The receive path finds the closing event's flags by its wire name, and the stall event's former name too.</summary>
  [Test]
  public async Task TheReceivePathAndTheAudit_ResolveTheClosingEventByName_AndTheStallEventByItsFormerNameAsync() {
    var catalog = _hostCatalog();
    var markers = new EventMarkerResolver(catalog);
    var audit = new AuditTypeResolver(catalog);

    await Assert.That(markers.Resolve("Whizbang.Sagas.SagaClosedEvent")).IsEqualTo((EventFlags?)EventFlags.None)
      .Because("a miss here is the 'Receive-path flag derivation MISS' warning, with the event's flags lost");
    await Assert.That(markers.Resolve("Whizbang.Sagas.SagaCompletionAbandonedEvent")).IsEqualTo((EventFlags?)EventFlags.None)
      .Because("rows and messages stored under the stall event's former name still resolve");
    await Assert.That(audit.TryResolve("Whizbang.Sagas.SagaClosedEvent, Whizbang.Sagas", out var resolved)).IsTrue()
      .Because("an unresolvable type is not audited under OptIn");
    await Assert.That(resolved).IsEqualTo(typeof(SagaClosedEvent));
  }

  // [Ephemeral] declared on the type, a base type, or an interface it implements, as the generator resolves it.
  private static EphemeralInfo? _declaredEphemeral(Type type) {
    var declared = type.GetCustomAttribute<EphemeralAttribute>(inherit: true)
      ?? type.GetInterfaces().Select(i => i.GetCustomAttribute<EphemeralAttribute>()).FirstOrDefault(a => a is not null);
    return declared is null ? null : new EphemeralInfo(declared.Destruction, declared.Storage, declared.RewindGraceSeconds, declared.TtlSeconds);
  }
}
