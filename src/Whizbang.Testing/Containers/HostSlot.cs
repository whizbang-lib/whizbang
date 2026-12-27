// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;

namespace Whizbang.Testing.Containers;

/// <summary>
/// One of a fixed number of places on this machine, held by one test process at a time (#3308). What a fixture names after
/// its slot (containers, a compose project) is its own for as long as it holds the slot, and the next run to take the slot
/// finds what the last one left there.
/// </summary>
/// <remarks>
/// <para>
/// The hold is a listening loopback port, one per slot. The operating system gives a port to one process at a time and
/// takes it back when that process ends, however it ends, so two runs never hold one slot and a killed run never leaves
/// one held: there is no file to go stale and no age to guess at. A port also has the reach the fixtures need. They
/// connect to <c>localhost</c>, so the runs that could share a container are exactly those that share its ports, whatever
/// checkout, user or temporary directory each has.
/// </para>
/// <para>
/// Nothing connects to the port. One that some other program holds counts as a taken slot, and the next one is used. The
/// ports lie below every platform's ephemeral range, so no outgoing connection lands on one.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/HostSlotTests.cs</tests>
public sealed class HostSlot : IDisposable {
  private readonly TcpListener _hold;

  private HostSlot(int index, TcpListener hold) {
    Index = index;
    _hold = hold;
  }

  /// <summary>Which slot this is, from 0; the lowest free one is taken, so runs that follow each other share slot 0.</summary>
  public int Index { get; }

  /// <summary>Takes the lowest free slot of <paramref name="count"/>.</summary>
  /// <param name="name">What the slots are for, as a failure names it.</param>
  /// <param name="firstPort">The loopback port that holds slot 0; slot n is held by the port n above it.</param>
  /// <param name="count">How many slots there are.</param>
  /// <returns>The slot, held until it is disposed or the process ends.</returns>
  /// <exception cref="InvalidOperationException">Every slot is held.</exception>
  public static HostSlot Take(string name, int firstPort, int count) {
    for (var index = 0; index < count; index++) {
      var hold = new TcpListener(IPAddress.Loopback, firstPort + index); // review-checks:allow the hold itself: a port the operating system releases when the process ends
      try {
        hold.Start();
        return new HostSlot(index, hold);
      } catch (SocketException) {
        hold.Dispose(); // Held by another run (or not ours to have): the next slot.
      }
    }
    throw new InvalidOperationException(
      $"Every slot for {name} on this machine is held (loopback ports {firstPort} to {firstPort + count - 1}): "
      + $"{count} test runs are using one each, or another program holds those ports.");
  }

  /// <summary>
  /// Lets the slot go for the next run. A child process this one is starting at that instant holds a copy of the port until
  /// it runs its own program, so a <see cref="Take"/> in the same moment can find the slot still held and use the next one.
  /// </summary>
  public void Dispose() => _hold.Dispose();
}
