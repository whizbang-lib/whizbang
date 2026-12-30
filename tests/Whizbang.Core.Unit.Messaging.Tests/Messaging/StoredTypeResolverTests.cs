// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>The shared resolver, over a type W! itself renamed: its ledger records the former name.</summary>
/// <code-under-test>src/Whizbang.Core/Messaging/StoredTypeResolver.cs</code-under-test>
public class StoredTypeResolverTests {
  private const string FORMER = "Whizbang.Core.Messaging.RedeliveryComposite, Whizbang.Core";
  private const string VERSION = ", Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
  private const string UNKNOWN = "Nobody.Declares.This, Nobody";
  private static readonly string _current = TypeNameFormatter.Format(typeof(RedeliveryComposite));

  [Test]
  public async Task ACurrentName_AFormerName_AndTheTypeItself_AreReadAsTheSameTypeAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();

    using (Assert.Multiple()) {
      foreach (var name in new[] { _current, _current + VERSION, FORMER, FORMER + VERSION }) {
        await Assert.That(StoredTypeResolver.TypeInfoOf(name, options)?.Type).IsEqualTo(typeof(RedeliveryComposite)).Because(name);
        await Assert.That(StoredTypeResolver.TryResolve(name, out var type)).IsTrue().Because(name);
        await Assert.That(type).IsEqualTo(typeof(RedeliveryComposite)).Because(name);
      }
      await Assert.That(StoredTypeResolver.TypeInfoOf(typeof(RedeliveryComposite), options)?.Type).IsEqualTo(typeof(RedeliveryComposite));
    }
  }

  [Test]
  [Arguments(UNKNOWN)]
  [Arguments("")]
  public async Task AnUnknownName_ResolvesToNothingAsync(string name) {
    using (Assert.Multiple()) {
      await Assert.That(StoredTypeResolver.TypeInfoOf(name, JsonContextRegistry.CreateCombinedOptions())).IsNull();
      await Assert.That(StoredTypeResolver.TryResolve(name, out _)).IsFalse();
      await Assert.That(StoredTypeResolver.TryGetCurrentName(name, out _)).IsFalse();
    }
  }

  [Test]
  public async Task OnlyAFormerName_HasAnotherCurrentNameAsync() {
    using (Assert.Multiple()) {
      await Assert.That(StoredTypeResolver.TryGetCurrentName(FORMER + VERSION, out var current)).IsTrue();
      await Assert.That(current).IsEqualTo(_current);
      await Assert.That(StoredTypeResolver.TryGetCurrentName(_current, out _)).IsFalse();
      await Assert.That(StoredTypeResolver.TryGetCurrentName(_current + VERSION, out _)).IsFalse()
        .Because("a version is not a rename, and asking again would only repeat the first answer");
    }
  }

  private sealed class Outer { public sealed record Nested; }

  [Test]
  public async Task ADiscriminator_FindsTheOneRegisteredNameItStandsForAsync() {
    var resolver = JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!;
    JsonContextRegistry.RegisterTypeName("Legacy.Shop+Opened, Legacy.One", typeof(Outer.Nested), resolver);
    JsonContextRegistry.RegisterTypeName("Legacy.Twice, Legacy.One", typeof(Outer.Nested), resolver);
    JsonContextRegistry.RegisterTypeName("Legacy.Twice, Legacy.Two", typeof(Outer), resolver);

    using (Assert.Multiple()) {
      await Assert.That(StoredTypeResolver.TryGetStoredName("Whizbang.Core.Messaging.RedeliveryComposite", out var former)).IsTrue();
      await Assert.That(former).IsEqualTo(FORMER);
      await Assert.That(StoredTypeResolver.TryGetStoredName("Legacy.Shop.Opened", out var nested)).IsTrue()
        .Because("a discriminator joins nested types with a dot");
      await Assert.That(nested).IsEqualTo("Legacy.Shop+Opened, Legacy.One");
      await Assert.That(StoredTypeResolver.TryGetStoredName("Legacy.Twice", out _)).IsFalse()
        .Because("a name two assemblies had says which neither of them it is");
      await Assert.That(StoredTypeResolver.TryGetStoredName("Nobody.Declares.This", out _)).IsFalse();
    }
  }

  [Test]
  public async Task AFullName_ResolvesInAnyAssemblyAsync() {
    await Assert.That(StoredTypeResolver.TryResolveInAnyAssembly(TypeNameFormatter.GetFullName(_current), out var type)).IsTrue();
    await Assert.That(type).IsEqualTo(typeof(RedeliveryComposite));
    await Assert.That(StoredTypeResolver.TryResolveInAnyAssembly("Nobody.Declares.This", out _)).IsFalse();
  }
}
