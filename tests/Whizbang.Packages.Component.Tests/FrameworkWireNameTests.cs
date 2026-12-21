// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Assembly = System.Reflection.Assembly;

namespace Whizbang.Packages.Component.Tests;

/// <summary>
/// Every framework message type resolves on receive (#3221). The binder resolves only the wire names the packages'
/// JSON context initializers register (#3137), so a framework message type, or a payload a transport puts in an
/// envelope, that its package forgets to register is dropped by every receiving service, and only there (#3206). These
/// tests find the types mechanically, by reflecting over every runtime package in <c>src/</c> as this receiving service
/// composes them, so a new message type or a new package is checked without anyone adding it to a list.
/// </summary>
/// <remarks>
/// A wire type is a public, concrete message type (an <see cref="IMessage"/> implementation) declared in a package, or
/// a concrete payload one of the package's JSON contexts declares a <see cref="MessageEnvelope{T}"/> for. An internal
/// message type is one no consumer can name or handle: the framework's own are in-memory carriers that are never sent
/// (a placeholder for an unresolvable composite child, the collective events a perspective sink builds). Interface and
/// <see cref="object"/> envelopes are left out: they are deliberately unregistered by name, so a receiver falls back to
/// the polymorphic envelope (WhizbangJsonContextTests). So is a polymorphic base another message type derives from
/// (the default saga event base): it is not sent as itself.
/// </remarks>
[Category("Component")]
[Category("Serialization")]
public sealed class FrameworkWireNameTests {
  private static readonly Type[] _knownWireTypes = [
    typeof(Whizbang.Core.Offloads.BodyClaimEnvelopePayload),
    typeof(JsonElement),
    typeof(Whizbang.Sagas.SagaClosedEvent),
    typeof(Whizbang.Sagas.CancelSagaCommand),
    typeof(UpdateStreamScopeCommand),
  ];

  [Test]
  public async Task EveryRuntimePackageInSrc_IsComposedIntoThisReceivingServiceAsync() {
    var missing = new List<string>();
    foreach (var package in _runtimePackageNames()) {
      try {
        Assembly.Load(new AssemblyName(package));
      } catch (FileNotFoundException) {
        missing.Add(package);
      }
    }

    await Assert.That(missing).IsEmpty()
      .Because("every runtime package must be a ProjectReference of Whizbang.Packages.Component.Tests, or its message "
        + "types are never checked: " + string.Join(", ", missing));
  }

  [Test]
  public async Task TheEnumeration_FindsTheKnownFrameworkWireTypesAsync() {
    // An independent fact: a discovery that silently finds too few would pass every check below.
    var found = _wireTypes().Select(w => w.Type).ToHashSet();
    await Assert.That(found.Contains(typeof(Whizbang.Sagas.SagaEventBase))).IsFalse()
      .Because("the default saga event base is the polymorphic base of the saga events, not a type sent as itself");

    foreach (var known in _knownWireTypes) {
      await Assert.That(found.Contains(known)).IsTrue().Because($"{known} is a framework wire type the enumeration missed");
    }
  }

  [Test]
  public async Task EveryFrameworkWireType_ResolvesByItsEnvelopeWireName_OnReceiveAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var binder = new MultiPassMessageTypeBinder();
    var failures = new List<string>();

    foreach (var (package, type) in _wireTypes()) {
      var envelope = typeof(MessageEnvelope<>).MakeGenericType(type);
      foreach (var (form, name) in _envelopeNames(type, envelope)) {
        _check(failures, $"{package}: {type.FullName} [{form}]", name, envelope, binder, options);
      }
      foreach (var (form, name) in _bareNames(type)) {
        _check(failures, $"{package}: {type.FullName} [{form}]", name, type, binder, options);
      }
    }

    await Assert.That(failures).IsEmpty()
      .Because("every framework wire type must resolve on receive; unresolved:\n" + string.Join("\n", failures));
  }

  [Test]
  public async Task EveryFormerName_ResolvesByItsEnvelopeWireName_OnReceiveAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var binder = new MultiPassMessageTypeBinder();
    var failures = new List<string>();
    var formerNames = _ledgerFormerNames().Concat(_catalogFormerNames()).Distinct().ToList();

    foreach (var (current, formerQualified) in formerNames) {
      var envelope = typeof(MessageEnvelope<>).MakeGenericType(current);
      var versionedFormer = formerQualified + _versionSuffix(current.Assembly);
      _check(failures, $"{formerQualified} [bare]", formerQualified, current, binder, options);
      _check(failures, $"{formerQualified} [bare, versioned]", versionedFormer, current, binder, options);
      _check(failures, $"{formerQualified} [envelope]", EnvelopeTypeNameHelper.Format(formerQualified), envelope, binder, options);
      _check(failures, $"{formerQualified} [envelope, versioned inner]", EnvelopeTypeNameHelper.Format(versionedFormer), envelope,
        binder, options);
    }

    // Controls: a former name each source records, so a scan that finds too few cannot pass.
    await Assert.That(formerNames).Contains((typeof(Whizbang.Core.Archival.ScheduledPrefixTruncate),
      "Whizbang.Core.Archival.ScheduledStreamClose, Whizbang.Core")).Because("Whizbang.Core's ledger records it");
    await Assert.That(formerNames).Contains((typeof(Whizbang.Sagas.SagaCompletionStalledEvent),
      "Whizbang.Sagas.SagaCompletionAbandonedEvent, Whizbang.Sagas")).Because("Whizbang.Sagas's ledger and generated catalog record it");
    await Assert.That(failures).IsEmpty()
      .Because("a message sent under a former name must still resolve on receive; unresolved:\n" + string.Join("\n", failures));
  }

  [Test]
  public async Task EveryPackageThatDeclaresWireTypes_ActivatesWithoutCodeNamingItAsync() {
    // An assembly no code touches is never loaded, so its own module initializer never runs. A package with wire types
    // must be Whizbang.Core (every service runs it) or turnkey, so a receiving service that only references it still
    // registers its wire names before the first message arrives.
    var notTurnkey = _wireTypes()
      .Select(w => w.Package)
      .Distinct(StringComparer.Ordinal)
      .Where(package => package != "Whizbang.Core" && !_registrarsOf(Assembly.Load(new AssemblyName(package))).Any())
      .ToList();

    await Assert.That(notTurnkey).IsEmpty()
      .Because("a package with wire types must declare [assembly: WhizbangTurnkeyPackage(typeof(...))] naming a registrar "
        + "with a public static Register(): " + string.Join(", ", notTurnkey));
  }

  private static void _check(
      List<string> failures, string label, string name, Type expected, MultiPassMessageTypeBinder binder,
      JsonSerializerOptions options) {
    var bound = binder.Bind(name);
    var info = JsonContextRegistry.GetTypeInfoByName(name, options);
    if (bound != expected || info?.Type != expected) {
      failures.Add($"{label}: '{name}' bound to {bound?.FullName ?? "nothing"}, type info {info?.Type.FullName ?? "none"}");
    }
  }

  // The forms a receiver is handed: the short wire name, the name a sender writes (the envelope's assembly-qualified
  // name, versions included), and the envelope rendering around the payload's versioned name.
  private static IEnumerable<(string Form, string Name)> _envelopeNames(Type type, Type envelope) {
    yield return ("envelope", TypeNameFormatter.Format(envelope));
    yield return ("envelope, versioned", TypeNameFormatter.AssemblyQualifiedName(envelope));
    yield return ("envelope, versioned inner", EnvelopeTypeNameHelper.Format(TypeNameFormatter.AssemblyQualifiedName(type)));
  }

  private static IEnumerable<(string Form, string Name)> _bareNames(Type type) {
    yield return ("bare", TypeNameFormatter.Format(type));
    yield return ("bare, versioned", TypeNameFormatter.AssemblyQualifiedName(type));
  }

  private static string _versionSuffix(Assembly assembly) {
    var full = TypeNameFormatter.AssemblyDisplayName(assembly);
    var comma = full.IndexOf(',', StringComparison.Ordinal);
    return comma < 0 ? string.Empty : full[comma..];
  }

  private static List<(string Package, Type Type)> _wireTypes() {
    var found = new List<(string Package, Type Type)>();
    var seen = new HashSet<Type>();
    foreach (var package in _runtimePackageNames()) {
      var assembly = Assembly.Load(new AssemblyName(package));
      foreach (var type in _messageTypes(assembly).Concat(_envelopePayloads(assembly))) {
        if (seen.Add(type)) {
          found.Add((package, type));
        }
      }
    }
    // A message type another one derives from is a polymorphic base, not sent as itself: its metadata, with its derived
    // types, is the consuming service's generated context's to own (a framework registration of the base alone would
    // shadow it).
    return [.. found.Where(w => !found.Any(other => other.Type != w.Type && w.Type.IsAssignableFrom(other.Type)))];
  }

  private static IEnumerable<Type> _messageTypes(Assembly assembly) =>
    _loadableTypes(assembly).Where(t =>
      t is { IsVisible: true, IsAbstract: false, IsInterface: false, ContainsGenericParameters: false }
      && typeof(IMessage).IsAssignableFrom(t)
      && t.GetCustomAttribute<CompilerGeneratedAttribute>() is null);

  private static IEnumerable<Type> _envelopePayloads(Assembly assembly) =>
    _loadableTypes(assembly)
      .Where(t => typeof(JsonSerializerContext).IsAssignableFrom(t))
      .SelectMany(t => t.GetCustomAttributesData())
      .Where(a => a.AttributeType == typeof(JsonSerializableAttribute))
      .Select(a => (Type)a.ConstructorArguments[0].Value!)
      .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(MessageEnvelope<>))
      .Select(t => t.GetGenericArguments()[0])
      .Where(t => t is { IsInterface: false, IsAbstract: false } && t != typeof(object));

  private static IEnumerable<Type> _loadableTypes(Assembly assembly) {
    try {
      return assembly.GetTypes();
    } catch (ReflectionTypeLoadException ex) {
      return ex.Types.Where(t => t is not null)!;
    }
  }

  private static IEnumerable<Type> _registrarsOf(Assembly assembly) =>
    assembly.GetCustomAttributes<WhizbangTurnkeyPackageAttribute>()
      .Select(a => a.Registrar)
      .Where(r => r.GetMethod("Register", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes) is not null);

  // Former names from every package's committed pinned-type ledger: the names its messages were sent under before a
  // rename. A bare former name lived in the type's own assembly; one recorded with an assembly is as recorded.
  private static IEnumerable<(Type Current, string FormerQualified)> _ledgerFormerNames() {
    foreach (var ledger in Directory.EnumerateFiles(Path.Combine(_repoRoot(), "src"), "pinned-type-ledger.json",
                 SearchOption.AllDirectories)) {
      using var document = JsonDocument.Parse(File.ReadAllText(ledger));
      foreach (var entry in document.RootElement.GetProperty("types").EnumerateArray()) {
        var assemblyName = entry.GetProperty("assembly").GetString()!;
        var clrTypeName = entry.GetProperty("clrTypeName").GetString()!;
        foreach (var former in entry.GetProperty("formerNames").EnumerateArray().Select(f => f.GetString()!)) {
          var current = Assembly.Load(new AssemblyName(assemblyName)).GetType(clrTypeName, throwOnError: true)!;
          yield return (current, _qualify(former, assemblyName));
        }
      }
    }
  }

  // Former names from the message-type catalog the host serves, the union every package's registration contributes to.
  private static List<(Type Current, string FormerQualified)> _catalogFormerNames() {
    var services = new ServiceCollection();
    ServiceRegistrationCallbacks.MessageTypeCatalog!(services);
    using var provider = services.BuildServiceProvider();
    return [.. provider.GetRequiredService<IMessageTypeCatalog>().GetAll().SelectMany(entry => entry.FormerNames.Select(former => (entry.Type, _qualify(former, entry.Type.Assembly.GetName().Name!))))];
  }

  private static string _qualify(string formerName, string assemblyName) =>
    formerName.Contains(',', StringComparison.Ordinal) ? formerName : $"{formerName}, {assemblyName}";

  // A runtime package: a project under src/ that packs (no IsPackable false) and is not an analyzer.
  private static IEnumerable<string> _runtimePackageNames() =>
    Directory.EnumerateFiles(Path.Combine(_repoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
      .Where(path => {
        if (path.EndsWith(".RoslynBaseline.csproj", StringComparison.Ordinal)) {
          return false;
        }
        var project = File.ReadAllText(path);
        return !project.Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal)
          && !project.Contains("<IsRoslynComponent>true</IsRoslynComponent>", StringComparison.Ordinal);
      })
      .Select(Path.GetFileNameWithoutExtension)
      .Select(name => name!)
      .Order(StringComparer.Ordinal);

  private static string _repoRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Whizbang.slnx"))) {
      dir = dir.Parent;
    }
    return dir?.FullName ?? throw new InvalidOperationException("Whizbang.slnx not found above the test binary.");
  }
}
