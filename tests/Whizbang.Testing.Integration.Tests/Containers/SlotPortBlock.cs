// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// Twenty loopback ports no other test process on this machine uses, for tests that hold slots: a build server runs this
/// project from several checkouts at once, and a test that names slot 0 needs it free. The block is held the way a slot is.
/// </summary>
internal sealed class SlotPortBlock : IDisposable {
  private readonly HostSlot _block = HostSlot.Take("a block of test ports", 22_000, 64);

  /// <summary>The first port of the block.</summary>
  public int First => 22_100 + (_block.Index * 20);

  public void Dispose() => _block.Dispose();
}
