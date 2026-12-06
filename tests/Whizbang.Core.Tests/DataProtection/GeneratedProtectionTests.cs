// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>A protected event as an application declares it: the generator protects it with no code of the application's.</summary>
public sealed record GeneratedProtectionRegistered(
    [DataSubjectId, StreamId] Guid CustomerId,
    [Protected(DataClass.PersonalData)] string FullName,
    [Protected(DataClass.Financial)] string? TaxId,
    [Protected(DataClass.PersonalData, purpose: "Marketing")] int? Score,
    string Country) : IEvent;

/// <summary>
/// Tests the glue the generator emits into this assembly's JSON context for <see cref="GeneratedProtectionRegistered"/>:
/// the type is registered with its subject ids, and the real combined options seal and open its protected members.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
public class GeneratedProtectionTests {
  private static readonly Guid _customer = Guid.CreateVersion7();
  private static readonly GeneratedProtectionRegistered _event = new(_customer, "Ada Lovelace", "TAX-9", 42, "GB");

  [Test]
  public async Task TheGenerator_RegistersTheType_WithItsMembersAndSubjectAsync() {
    var members = ProtectedTypes.MembersOf(typeof(GeneratedProtectionRegistered));

    await Assert.That(ProtectedTypes.IsProtected(typeof(GeneratedProtectionRegistered))).IsTrue();
    await Assert.That(members.Select(m => m.Name)).IsEquivalentTo(["FullName", "TaxId", "Score"]);
    await Assert.That(ProtectedTypes.SubjectIdsOf(_event)).IsEquivalentTo([_customer]);
  }

  [Test]
  public async Task TheGeneratedContext_SealsProtectedMembers_AndOpensThemUnderTheLeaseAsync() {
    var store = new FakeSubjectKeyStore();
    var leases = new ProtectedPayloadLeases(new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(GeneratedProtectionRegistered));

    string json;
    await using (var write = await leases.AcquireForWriteAsync(_event)) {
      using (write.Enter()) {
        json = JsonSerializer.Serialize(_event, typeInfo);
      }
    }
    object? read;
    await using (var lease = await leases.AcquireForReadAsync(typeof(GeneratedProtectionRegistered), json)) {
      using (lease.Enter()) {
        read = JsonSerializer.Deserialize(json, typeInfo);
      }
    }

    await Assert.That(json).DoesNotContain("Ada Lovelace");
    await Assert.That(json).DoesNotContain("TAX-9");
    await Assert.That(json).Contains("\"Country\":\"GB\"");
    await Assert.That(read).IsEqualTo(_event);
    await Assert.That(() => JsonSerializer.Serialize(_event, typeInfo)).Throws<ProtectedDataException>();
  }
}
