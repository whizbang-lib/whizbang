// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Interfaces;

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

/// <summary>
/// #3275: the emulator's setup ran in its data source's constructor, which TUnit calls while it discovers tests. On a
/// loaded host the setup took longer than TUnit's five-minute discovery deadline, and the run ended as a "test session
/// failure" with 0 tests and no cause, while the emulator it was waiting for came up. The setup runs when TUnit
/// initializes the source for the first test that uses it, where a failure is that test's failure, with its cause.
/// </summary>
public class ServiceBusEmulatorFixtureSourceTests {
  [Test]
  public async Task TheSource_StartsTheEmulatorWhenATestNeedsIt_NotDuringTestDiscoveryAsync() {
    var source = new ServiceBusEmulatorFixtureSource();
    object asTUnitSeesIt = source;

    await Assert.That(asTUnitSeesIt is IAsyncInitializer).IsTrue()
      .Because("TUnit initializes an IAsyncInitializer data source before the first test that uses it runs");
    await Assert.That(asTUnitSeesIt is IAsyncDiscoveryInitializer).IsFalse()
      .Because("an IAsyncDiscoveryInitializer is initialized during discovery, under discovery's deadline");
    await Assert.That(source.Emulator).IsSameReferenceAs(ServiceBusEmulatorFixtureSource.Fixture);
  }
}
