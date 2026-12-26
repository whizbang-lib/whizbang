// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Serialization;

/// <summary>
/// #3253: the polymorphic metadata <see cref="JsonContextRegistry"/> builds for a set of options lives exactly as long as
/// those options. It was kept in process-wide dictionaries keyed by the options' hash code, so every set of options a
/// process ever read a message base through stayed in memory for good, with the metadata of every type resolved through
/// it (close to a megabyte each), and two sets whose hash codes collided would have shared metadata bound to one of them.
/// </summary>
/// <docs>fundamentals/messages/json-serialization</docs>
[NotInParallel("JsonContextRegistryMutation")]   // PolymorphicQuarantineTests registers derived types of the same bases
[Category("Core")]
[Category("Serialization")]
public class JsonContextRegistryRetentionTests {
  [Test]
  public async Task OptionsNoOneHolds_AreCollected_WithEveryPolymorphicTypeInfoReadThroughThemAsync() {
    WeakReference? options = null;
    // A thread of its own: a generated context keeps its last type infos per thread, and they end with it.
    var reader = new Thread(() => options = _readEveryPolymorphicShape());
    reader.Start();
    reader.Join();

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    await Assert.That(options!.IsAlive).IsFalse()
      .Because("nothing references the options any more, so what the registry built for them goes with them");
  }

  [Test]
  public async Task TypeInfosAreReusedForTheSameOptions_AndNeverSharedWithOthersAsync() {
    var first = JsonContextRegistry.CreateCombinedOptions();
    var second = JsonContextRegistry.CreateCombinedOptions();

    await Assert.That(ReferenceEquals(JsonContextRegistry.GetPolymorphicTypeInfo<IMessage>(first), JsonContextRegistry.GetPolymorphicTypeInfo<IMessage>(first))).IsTrue();
    await Assert.That(ReferenceEquals(JsonContextRegistry.GetLazyPolymorphicTypeInfo<IMessage>(first), JsonContextRegistry.GetLazyPolymorphicTypeInfo<IMessage>(first))).IsTrue();
    await Assert.That(ReferenceEquals(JsonContextRegistry.GetLazyPolymorphicTypeInfo<IMessage>(second)!.Options, second)).IsTrue()
      .Because("a type info is bound to the options it was built for");
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static WeakReference _readEveryPolymorphicShape() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    _ = JsonContextRegistry.GetPolymorphicTypeInfo<IMessage>(options);
    _ = JsonContextRegistry.GetPolymorphicListTypeInfo<IMessage>(options);
    _ = JsonContextRegistry.GetPolymorphicEnvelopeTypeInfo<IMessage>(options);
    _ = JsonContextRegistry.GetLazyPolymorphicTypeInfo<IMessage>(options);
    _ = JsonContextRegistry.GetLazyPolymorphicListTypeInfo<IMessage>(options);
    _ = JsonContextRegistry.GetLazyPolymorphicEnvelopeTypeInfo<IMessage>(options);
    return new WeakReference(options);
  }
}
