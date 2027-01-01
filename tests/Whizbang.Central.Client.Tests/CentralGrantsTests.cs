// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Central.Client.Tests;

/// <summary>
/// #2852: grants are denied by default and enrolled as read and create unless more is asked for, by exact name.
/// </summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralGrants.cs</code-under-test>
public class CentralGrantsTests {
  [Test]
  public async Task NoGrantsNamed_IsReadAndCreate_AndNamedGrantsAreTakenOnceInOrderAsync() {
    await Assert.That(CentralGrants.Normalize(null)).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_CREATE]);
    await Assert.That(CentralGrants.Normalize(["keys:describe", "keys:destroy", "keys:describe"]))
      .IsEquivalentTo([CentralGrants.KEYS_DESTROY, CentralGrants.KEYS_DESCRIBE]);
    await Assert.That(CentralGrants.Normalize([])).IsEmpty();
    await Assert.That(CentralGrants.All.Count).IsEqualTo(4);
  }

  [Test]
  public async Task TheClientsExceptions_CarryTheirMessageAndCauseAsync() {
    var cause = new InvalidOperationException("cause");

    await Assert.That(new CentralServiceUnavailableException().Message).IsNotEmpty();
    await Assert.That(new CentralServiceUnavailableException("down", cause).InnerException).IsSameReferenceAs(cause);
    await Assert.That(new CentralAccessDeniedException().Message).IsNotEmpty();
    await Assert.That(new CentralAccessDeniedException("refused", cause).InnerException).IsSameReferenceAs(cause);
  }

  [Test]
  public async Task AnUnknownGrant_IsRefused_AndNamesAreExactAsync() {
    var refused = await Assert.That(() => CentralGrants.Normalize(["keys:read", "KEYS:DESTROY"])).Throws<ArgumentException>();

    await Assert.That(refused!.Message).Contains("KEYS:DESTROY");
    await Assert.That(CentralGrants.IsKnown("keys:read")).IsTrue();
    await Assert.That(CentralGrants.IsKnown("Keys:Read")).IsFalse();
    await Assert.That(CentralGrants.IsKnown(null)).IsFalse();
  }
}
