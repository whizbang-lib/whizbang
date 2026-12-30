// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.Offloads;
using Whizbang.Core.Security;

namespace Whizbang.Central.Tests;

/// <summary>
/// #3361: signatures that need the signing key at the same moment share one load of it. The rest of the rotation is in
/// the unit project's CentralSigningKeysTests.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralSigningKeys.cs</code-under-test>
public class CentralSigningKeysConcurrencyTests {
  [Test]
  public async Task TwoFirstSignaturesAtOnce_LoadOneKey_AndBothSignWithItAsync() {
    using var central = new CentralFixture();
    var wrapper = new HeldWrapper(central.Wrapper);
    using var keys = new CentralSigningKeys(central.Registry, wrapper, central.Options, central.Clock);

    // The first is held unwrapping the key it created, so the second finds none loaded and waits for the first.
    var first = _signWithAsync(keys);
    var second = _signWithAsync(keys);
    await Assert.That(second.IsCompleted).IsFalse();
    wrapper.Release.SetResult();

    await Assert.That(await second).IsEqualTo(await first);
    await Assert.That(wrapper.Unwrapped).IsEqualTo(1);
    await Assert.That(central.Registry.SigningKeys.Count).IsEqualTo(1);
  }

  // The id of the key that signs now, as the token it signs names it.
  private static async Task<string> _signWithAsync(CentralSigningKeys keys) {
    using var token = CompactJwt.Parse(await keys.SignAsync(static w => w.WriteString("sub", "orders"), CancellationToken.None))!;
    return token.KeyId!;
  }

  /// <summary>A wrapper that holds every unwrap until released, counting them.</summary>
  private sealed class HeldWrapper(LocalAesKeyWrapper inner) : IMessageBodyKeyWrapper {
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal int Unwrapped { get; private set; }

    public string KeyId => inner.KeyId;

    public string WrapAlgorithm => inner.WrapAlgorithm;

    public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) =>
      inner.WrapAsync(dataKey, associatedData, cancellationToken);

    public async ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) {
      Unwrapped++;
      await Release.Task;
      return await inner.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken);
    }
  }
}
