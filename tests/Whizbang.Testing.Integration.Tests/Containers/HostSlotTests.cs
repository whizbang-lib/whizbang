// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// A slot is held by one run at a time and is free again as soon as that run lets go (#3308). The hold is a loopback port,
/// which the operating system gives to one listener at a time whatever process it is in, so two holders in this process
/// stand for two test runs on one machine.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/HostSlot.cs</code-under-test>
[NotInParallel] // With no test at all: see SlotPortBlock.
public sealed class HostSlotTests : IDisposable {
  private readonly SlotPortBlock _ports = new();

  public void Dispose() => _ports.Dispose();

  [Test]
  public async Task TwoRunsAtOnce_HoldDifferentSlotsAsync() {
    using var first = HostSlot.Take("the test", _ports.First, 3);
    using var second = HostSlot.Take("the test", _ports.First, 3);

    await Assert.That(first.Index).IsEqualTo(0);
    await Assert.That(second.Index).IsEqualTo(1);
  }

  [Test]
  public async Task ARunThatFollowsAnother_TakesTheSameSlot_WhileALaterOneIsStillHeldAsync() {
    var first = HostSlot.Take("the test", _ports.First, 3);
    using var second = HostSlot.Take("the test", _ports.First, 3);
    first.Dispose();

    using var next = HostSlot.Take("the test", _ports.First, 3);

    await Assert.That(next.Index).IsEqualTo(0);
  }

  [Test]
  public async Task WhenEverySlotIsHeld_TheFailureNamesWhatForAndThePortsAsync() {
    using var other = new TcpListener(IPAddress.Loopback, _ports.First); // held by a program that is not a test run
    other.Start();
    using var last = HostSlot.Take("the test", _ports.First, 2);
    await Assert.That(last.Index).IsEqualTo(1);

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => {
      using var none = HostSlot.Take("the test", _ports.First, 2);
      await Task.CompletedTask;
    });

    await Assert.That(failure!.Message).Contains("the test").And.Contains($"{_ports.First} to {_ports.First + 1}");
  }
}
