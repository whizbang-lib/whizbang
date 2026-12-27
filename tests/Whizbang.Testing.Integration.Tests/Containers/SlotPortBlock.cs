// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// Twenty loopback ports no other test process on this machine uses, for tests that hold slots: a build server runs this
/// project from several checkouts at once, and a test that names slot 0 needs it free. The block is held the way a slot is.
/// </summary>
/// <remarks>
/// A class that uses one runs with no other test (<c>[NotInParallel]</c>, no key). A child process holds a copy of every
/// open port from the moment it is forked until it runs its own program, so while other tests start processes (docker, a
/// tool) a slot just let go can still be held, and a test that expects slot 0 back gets slot 1. Measured on 2026-12-27 with
/// four threads starting processes: 2% of releases on Linux and 12% on macOS, and none with no process being started.
/// </remarks>
internal sealed class SlotPortBlock : IDisposable {
  private readonly HostSlot _block = HostSlot.Take("a block of test ports", 22_000, 64);

  /// <summary>The first port of the block.</summary>
  public int First => 22_100 + (_block.Index * 20);

  public void Dispose() => _block.Dispose();
}
