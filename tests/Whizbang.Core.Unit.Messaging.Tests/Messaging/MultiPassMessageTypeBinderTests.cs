// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A command the generated JSON context of this assembly registers by name, so the binder can find it.</summary>
public sealed record BinderProbeCommand(string Value) : ICommand;

/// <summary>A second registered command, for the ambiguous full-name case.</summary>
public sealed record BinderProbeOtherCommand(string Value) : ICommand;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// The binder resolves a name through the generated type registry (#3137): only a type a generated JSON context
/// registered can be bound, which is also the only kind the transport can read, and nothing is looked up by reflection.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/MultiPassMessageTypeBinder.cs</code-under-test>
public class MultiPassMessageTypeBinderTests {
  private const string ASSEMBLY = "Whizbang.Core.Unit.Messaging.Tests";
  private const string PROBE_FULL_NAME = "Whizbang.Core.Tests.Messaging.BinderProbeCommand";

  [Test]
  public async Task Bind_FullStrongName_HitsPass1Async() {
    var binder = new MultiPassMessageTypeBinder();
#pragma warning disable RS0030 // the full strong name is the input under test
    var name = typeof(BinderProbeCommand).AssemblyQualifiedName!;
#pragma warning restore RS0030

    var (type, pass) = binder.BindWithDiagnostics(name);

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.ExactStrongName);
  }

  [Test]
  public async Task Bind_TheStoredWireName_HitsPass1Async() {
    // "Namespace.Type, Assembly" carries no version to disagree with, so it is an exact match.
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics(TypeNameFormatter.Format(typeof(BinderProbeCommand)));

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.ExactStrongName);
  }

  [Test]
  public async Task Bind_VersionMetadataDiffersFromTheLoadedType_HitsPass2Async() {
    var binder = new MultiPassMessageTypeBinder();
    var name = $"{PROBE_FULL_NAME}, {ASSEMBLY}, Version=99.99.99.99, Culture=neutral, PublicKeyToken=null";

    var (type, pass) = binder.BindWithDiagnostics(name);

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.AssemblySimpleName)
      .Because("the version on the wire is not the loaded one, so only the metadata-stripped name matches");
  }

  [Test]
  public async Task Bind_AssemblyNameWrong_HitsPass3Async() {
    // The assembly was renamed: the type's full name still matches one registered type.
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics($"{PROBE_FULL_NAME}, RenamedAssembly");

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.TypeFullNameAcrossAssemblies);
  }

  [Test]
  public async Task Bind_ATypeNoGeneratedContextRegistered_IsAMissAsync() {
    // System.String is loaded, but no generated context registered it by name: a lookup by reflection would find it
    // (and the native compiler cannot guarantee it is there), the registry does not.
    var binder = new MultiPassMessageTypeBinder();
#pragma warning disable RS0030 // the full strong name is the input under test
    var name = typeof(string).AssemblyQualifiedName!;
#pragma warning restore RS0030

    var (type, pass) = binder.BindWithDiagnostics(name);

    await Assert.That(type).IsNull();
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.Miss);
  }

  [Test]
  public async Task Bind_AnUnregisteredTypeUnderAnotherAssembly_IsAMissAsync() {
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics("System.String, NonExistentAssemblyName");

    await Assert.That(type).IsNull()
      .Because("pass 3 searches the registered names, not every loaded assembly");
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.Miss);
  }

  [Test]
  public async Task Bind_AFullNameTwoRegisteredTypesShare_IsAMissAsync() {
    // Two different types registered under one full name in two assemblies: pass 3 cannot tell which one a third
    // assembly name meant, so it binds neither rather than read the message as the wrong type.
    JsonContextRegistry.RegisterTypeName("Binder.Probe.Ambiguous, AssemblyA", typeof(BinderProbeCommand), _resolver());
    JsonContextRegistry.RegisterTypeName("Binder.Probe.Ambiguous, AssemblyB", typeof(BinderProbeOtherCommand), _resolver());
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics("Binder.Probe.Ambiguous, AssemblyC");

    await Assert.That(type).IsNull();
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.Miss);
  }

  [Test]
  public async Task Bind_AFullNameOneTypeIsRegisteredUnderTwice_StillHitsPass3Async() {
    // One type under two names that share a full name (a type registered by two contexts) is not ambiguous.
    JsonContextRegistry.RegisterTypeName("Binder.Probe.Twice, AssemblyA", typeof(BinderProbeCommand), _resolver());
    JsonContextRegistry.RegisterTypeName("Binder.Probe.Twice, AssemblyB", typeof(BinderProbeCommand), _resolver());
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics("Binder.Probe.Twice, AssemblyC");

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.TypeFullNameAcrossAssemblies);
  }

  [Test]
  public async Task Bind_ANameRegisteredAfterAnEarlierLookup_IsFoundByPass3Async() {
    // A context whose assembly loads late registers after the full-name index was first built; the index must not
    // keep answering from before the registration.
    _ = new MultiPassMessageTypeBinder().BindWithDiagnostics("Binder.Probe.Late, Anything");
    JsonContextRegistry.RegisterTypeName("Binder.Probe.Late, LateAssembly", typeof(BinderProbeCommand), _resolver());

    var (type, pass) = new MultiPassMessageTypeBinder().BindWithDiagnostics("Binder.Probe.Late, RenamedLateAssembly");

    await Assert.That(type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.TypeFullNameAcrossAssemblies);
  }

  [Test]
  public async Task Bind_NoMatch_ReturnsNullMissAsync() {
    var binder = new MultiPassMessageTypeBinder();

    var (type, pass) = binder.BindWithDiagnostics("Definitely.Not.A.Real.Type, NopeAssembly");

    await Assert.That(type).IsNull();
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.Miss);
  }

  [Test]
  public async Task Bind_Cached_ReturnsSameInstanceOnSecondCallAsync() {
    var binder = new MultiPassMessageTypeBinder();
    var name = TypeNameFormatter.Format(typeof(BinderProbeCommand));

    var first = binder.Bind(name);
    var second = binder.Bind(name);

    await Assert.That(first).IsEqualTo(second);
    await Assert.That(first).IsEqualTo(typeof(BinderProbeCommand));
  }

  [Test]
  public async Task Bind_EmptyOrNullInput_ReturnsMissAsync() {
    var binder = new MultiPassMessageTypeBinder();

    await Assert.That(binder.Bind("")).IsNull();
    await Assert.That(binder.Bind(null!)).IsNull();
  }

  [Test]
  public async Task BindWithDiagnostics_GenericEnvelopeType_ResolvesAsync() {
    // The generated context registers each message's envelope by name too; its name nests the payload's.
    var binder = new MultiPassMessageTypeBinder();
#pragma warning disable RS0030 // the full strong name is the input under test
    var name = typeof(MessageEnvelope<BinderProbeCommand>).AssemblyQualifiedName!;
#pragma warning restore RS0030

    var (type, pass) = binder.BindWithDiagnostics(name);

    await Assert.That(type).IsEqualTo(typeof(MessageEnvelope<BinderProbeCommand>));
    await Assert.That(pass).IsEqualTo(MessageTypeBinderPass.ExactStrongName);
  }

  [Test]
  public async Task Bind_PastTheCacheCapacity_StillResolvesButCachesNoMoreAsync() {
    // The names come from senders. Pass 3 ignores the assembly part, so one real type has endless
    // spellings, and misses are cached too; without a cap every new spelling is held forever.
    var binder = new MultiPassMessageTypeBinder(capacity: 3);

    for (var i = 0; i < 3; i++) {
      _ = binder.Bind($"{PROBE_FULL_NAME}, Spelling{i}");
    }
    var past = binder.BindWithDiagnostics($"{PROBE_FULL_NAME}, SpellingPastTheCap");
    var missPast = binder.BindWithDiagnostics("No.Such.Type, Anything");

    await Assert.That(past.Type).IsEqualTo(typeof(BinderProbeCommand));
    await Assert.That(missPast.Pass).IsEqualTo(MessageTypeBinderPass.Miss);
    await Assert.That(binder.CachedCount).IsEqualTo(3)
      .Because("a full cache keeps answering but stops growing");
  }

  [Test]
  public async Task Bind_DefaultCapacity_IsBoundedAsync() {
    await Assert.That(new MultiPassMessageTypeBinder().Capacity).IsEqualTo(MultiPassMessageTypeBinder.DEFAULT_CAPACITY);
  }

  [Test]
  public async Task Constructor_ACapacityBelowOne_IsRejectedAsync() {
    await Assert.That(() => new MultiPassMessageTypeBinder(capacity: 0)).Throws<ArgumentOutOfRangeException>();
  }

  private static System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver _resolver() =>
    new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
}
