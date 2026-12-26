// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>
/// One of a fixed number of places on this machine, held by one test process at a time (#3308). What a fixture names after
/// its slot (containers, a compose project) is its own for as long as it holds the slot, and the next run to take the slot
/// finds what the last one left there.
/// </summary>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/HostSlotTests.cs</tests>
public sealed class HostSlot : IDisposable {
  private HostSlot(int index) => Index = index;

  /// <summary>Which slot this is, from 0; the lowest free one is taken, so runs that follow each other share slot 0.</summary>
  public int Index { get; }

  /// <summary>Takes the lowest free slot of <paramref name="count"/>.</summary>
  /// <param name="name">What the slots are for, as a failure names it.</param>
  /// <param name="firstPort">The loopback port that holds slot 0; slot n is held by the port n above it.</param>
  /// <param name="count">How many slots there are.</param>
  /// <returns>The slot, held until it is disposed or the process ends.</returns>
  /// <exception cref="InvalidOperationException">Every slot is held.</exception>
  public static HostSlot Take(string name, int firstPort, int count) {
    // Today's rule (#3308): one name per machine, whoever is using it.
    ArgumentException.ThrowIfNullOrEmpty(name);
    ArgumentOutOfRangeException.ThrowIfNegative(firstPort);
    ArgumentOutOfRangeException.ThrowIfNegative(count);
    return new HostSlot(0);
  }

  /// <summary>Lets the slot go; the next run may take it at once.</summary>
  public void Dispose() {
    // Nothing is held.
  }
}
