// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The pieces of the SQL engine's Entity Framework Core query source that depend on how the context and the service are
/// set up (#3166): the table it reads, the protected storage it guards against, and the time to live it applies. The
/// reads themselves run in the two-engine baseline.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePerspectiveQuerySource.cs</code-under-test>
[Category("Shard1")]
public class EFCorePerspectiveQuerySourceTests {
  [Test]
  public async Task TheTable_IsTheMappedOne_InItsSchema_ElseTheRegisteredNameAsync() {
    await Assert.That(EFCorePerspectiveQuerySourceParts.QualifiedTable("app", "wh_per_item", "fallback"))
      .IsEqualTo("\"app\".\"wh_per_item\"");
    await Assert.That(EFCorePerspectiveQuerySourceParts.QualifiedTable(null, "wh_per_item", "fallback"))
      .IsEqualTo("\"wh_per_item\"");
    await Assert.That(EFCorePerspectiveQuerySourceParts.QualifiedTable(null, null, "we\"ird"))
      .IsEqualTo("\"we\"\"ird\"");
  }

  [Test]
  public async Task TheProtectedStorage_IsTheServicesDefault_ElseSealedAsync() {
    await Assert.That(EFCorePerspectiveQuerySourceParts.DefaultStorage(null))
      .IsEqualTo(ProtectedStorage.Ciphertext);
    await Assert.That(EFCorePerspectiveQuerySourceParts.DefaultStorage(
        new ProtectedPayloadLeases(null, new AesGcmFieldCipher()) { DefaultProjectionStorage = ProtectedStorage.Plaintext }))
      .IsEqualTo(ProtectedStorage.Plaintext);
  }

  [Test]
  public async Task TheUnsettledMembers_AreTheServicesConversions_ElseNoneAsync() {
    // #3186: the guard learns which members are still converting from the service; a read outside one guards none extra.
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());

    await Assert.That(EFCorePerspectiveQuerySourceParts.Conversions(null)).IsNull();
    await Assert.That(EFCorePerspectiveQuerySourceParts.Conversions(leases)).IsSameReferenceAs(leases.Conversions);
  }

  [Test]
  public async Task ATimeToLive_IsAppliedOnlyWhenTheModelHasOneAsync() {
    await Assert.That(EFCorePerspectiveQuerySourceParts.ExpiresAfter(-1)).IsNull();
    await Assert.That(EFCorePerspectiveQuerySourceParts.ExpiresAfter(0)).IsEqualTo(0);
    await Assert.That(EFCorePerspectiveQuerySourceParts.ExpiresAfter(60)).IsEqualTo(60);
  }
}
