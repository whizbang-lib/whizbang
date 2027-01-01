// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3334: the external issuer's key is one key, however many tests first use it at the same moment. On macOS
/// <see cref="RSA.Create(int)"/> generates its key pair on first use without a lock, so two tests that shared such an
/// instance could publish one key and sign with another.
/// </summary>
[Category("Integration")]
public class ExternalIssuerKeyTests {
  [Test]
  public async Task FirstUsesAtTheSameMoment_PublishAndSignWithOneKeyAsync() {
    const int USERS = 8;
    var key = new ExternalIssuerKey();
    byte[] data = [1, 2, 3];
    var published = new RSAParameters[USERS];
    var signatures = new byte[USERS][];
    using var together = new Barrier(USERS);

    // A thread each, so all of them reach the barrier whatever the thread pool is doing.
    await Task.WhenAll(Enumerable.Range(0, USERS).Select(user => Task.Factory.StartNew(() => {
      together.SignalAndWait();
      published[user] = key.PublicKey;
      signatures[user] = key.Sign(data);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

    using var verifier = RSA.Create(key.PublicKey);
    await Assert.That(published.Select(static p => Convert.ToHexString(p.Modulus!)).Distinct().Count()).IsEqualTo(1);
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518).
    await Assert.That(signatures.All(s => verifier.VerifyData(data, s, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))).IsTrue();
#pragma warning restore S5542
  }
}
