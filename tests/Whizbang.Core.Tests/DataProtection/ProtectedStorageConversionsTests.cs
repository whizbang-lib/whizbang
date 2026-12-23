// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Which protected members of perspective models are not yet settled in the stored form this instance writes (#3186): a
/// member whose rows may still hold another form is queried as ciphertext, opened on read and never filtered, ordered or
/// projected by the database, until the rebuild that rewrites its rows has finished.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedStorageConversions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
public class ProtectedStorageConversionsTests {
  private sealed class ModelA;
  private sealed class ModelB;

  private static readonly ProtectedMember _plaintext = new("Email", DataClass.PersonalData, null, 0) { Storage = ProtectedStorage.Plaintext };
  private static readonly ProtectedMember _ciphertext = new("Iban", DataClass.Financial, null, 0) { Storage = ProtectedStorage.Ciphertext };
  private static readonly ProtectedMember _byDefault = new("Phone", DataClass.PersonalData, null, 0);

  [Test]
  public async Task NothingRecorded_LeavesEveryMemberToItsOwnStorageAsync() {
    var conversions = new ProtectedStorageConversions();

    await Assert.That(conversions.IsUnsettled(typeof(ModelA), "Email")).IsFalse();
    await Assert.That(conversions.Unsettled).IsEmpty();
    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _plaintext, ProtectedStorage.Ciphertext)).IsEqualTo(ProtectedStorage.Plaintext);
    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _ciphertext, ProtectedStorage.Plaintext)).IsEqualTo(ProtectedStorage.Ciphertext);
    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _byDefault, ProtectedStorage.Plaintext)).IsEqualTo(ProtectedStorage.Plaintext);
  }

  [Test]
  public async Task AnUnsettledMember_IsQueriedAsCiphertext_WhateverItsStorageSaysAsync() {
    var conversions = new ProtectedStorageConversions();

    conversions.Replace([(typeof(ModelA), "Email"), (typeof(ModelA), "Phone")]);

    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _plaintext, ProtectedStorage.Ciphertext)).IsEqualTo(ProtectedStorage.Ciphertext);
    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _byDefault, ProtectedStorage.Plaintext)).IsEqualTo(ProtectedStorage.Ciphertext)
      .Because("a default changed to plaintext is converting until the rebuild finishes");
    await Assert.That(conversions.QueryStorageOf(typeof(ModelA), _ciphertext, ProtectedStorage.Plaintext)).IsEqualTo(ProtectedStorage.Ciphertext);
  }

  [Test]
  public async Task AMember_IsUnsettledOnlyOnTheModelThatRecordsItAsync() {
    var conversions = new ProtectedStorageConversions();

    conversions.Replace([(typeof(ModelA), "Email")]);

    await Assert.That(conversions.IsUnsettled(typeof(ModelA), "Email")).IsTrue();
    await Assert.That(conversions.IsUnsettled(typeof(ModelB), "Email")).IsFalse().Because("another model's member of the same name settles on its own");
    await Assert.That(conversions.IsUnsettled(typeof(ModelA), "Phone")).IsFalse();
    await Assert.That(conversions.QueryStorageOf(typeof(ModelB), _plaintext, ProtectedStorage.Ciphertext)).IsEqualTo(ProtectedStorage.Plaintext);
  }

  [Test]
  public async Task Replace_TakesTheWholeSet_SoASettledMemberIsQueryableAgainAsync() {
    var conversions = new ProtectedStorageConversions();
    conversions.Replace([(typeof(ModelA), "Email"), (typeof(ModelB), "Email")]);

    conversions.Replace([(typeof(ModelB), "Email")]);

    await Assert.That(conversions.IsUnsettled(typeof(ModelA), "Email")).IsFalse();
    await Assert.That(conversions.IsUnsettled(typeof(ModelB), "Email")).IsTrue();
    await Assert.That(conversions.Unsettled).IsEquivalentTo([(typeof(ModelB), "Email")]);
  }

  [Test]
  public async Task Arguments_AreRequiredAsync() {
    var conversions = new ProtectedStorageConversions();

    await Assert.That(() => conversions.Replace(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => conversions.IsUnsettled(null!, "Email")).Throws<ArgumentNullException>();
    await Assert.That(() => conversions.IsUnsettled(typeof(ModelA), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => conversions.QueryStorageOf(null!, _plaintext, ProtectedStorage.Ciphertext)).Throws<ArgumentNullException>();
    await Assert.That(() => conversions.QueryStorageOf(typeof(ModelA), null!, ProtectedStorage.Ciphertext)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheLeases_CarryTheServicesConversions_OneSharedInstanceAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();

    var leases = provider.GetRequiredService<ProtectedPayloadLeases>();

    await Assert.That(leases.Conversions).IsSameReferenceAs(provider.GetRequiredService<ProtectedStorageConversions>());
    await Assert.That(ProtectedPayloadLeases.None.Conversions.Unsettled).IsEmpty();
  }
}
