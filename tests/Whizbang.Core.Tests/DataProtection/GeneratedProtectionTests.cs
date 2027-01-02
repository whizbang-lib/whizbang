// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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

/// <summary>A protected event whose subject id and protected member were renamed in version 2.</summary>
[SchemaVersion(2)]
public sealed record GeneratedProtectionRenamed(
    [DataSubjectId, StreamId, InVersions(Through = 1, Name = "CustomerId", Reason = "Not only customers")] Guid PersonId,
    [Protected(DataClass.PersonalData), InVersions(Through = 1, Name = "FullName", Reason = "What they go by")] string DisplayName) : IEvent;

/// <summary>
/// Tests the glue the generator emits into this assembly's JSON context for <see cref="GeneratedProtectionRegistered"/>:
/// the type is registered with its subject ids, and the real combined options seal and open its protected members.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
public class GeneratedProtectionTests {
  /// <summary>
  /// #3375: a protected event written before its subject id and its protected member were renamed. Its subject is what finds
  /// the key, so read by today's name alone, the value could not be opened and was as good as erased.
  /// </summary>
  [Test]
  public async Task AProtectedEventFromBeforeARename_IsStillOpenedAsync() {
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new FakeSubjectKeyStore(), Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());
    var typeInfo = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(GeneratedProtectionRenamed));
    var today = new GeneratedProtectionRenamed(Guid.CreateVersion7(), "Ada Lovelace");
    string before;
    using (FormerNameWriting.DecideForTesting(isNeeded: false))
    using (leases.EnterForWrite(today)) {
      before = JsonSerializer.Serialize(today, typeInfo).Replace("\"PersonId\"", "\"CustomerId\"", StringComparison.Ordinal)
        .Replace("\"DisplayName\"", "\"FullName\"", StringComparison.Ordinal);
    }
    await Assert.That(before).Contains("CustomerId").And.Contains("FullName").And.DoesNotContain("Ada Lovelace");

    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(GeneratedProtectionRenamed), JsonElement.Parse(before))).IsEquivalentTo([today.PersonId]);
    object? read;
    using (leases.EnterForRead(typeof(GeneratedProtectionRenamed), before)) {
      read = JsonSerializer.Deserialize(before, typeInfo);
    }
    await Assert.That(read).IsEqualTo(today);
  }

  /// <summary>
  /// #3375: while a service may read a former name, a value is written under it too. It is sealed there as under its own, and
  /// its subject is there to find the key by, or erasing the person would leave a copy.
  /// </summary>
  [Test]
  public async Task AProtectedMember_IsSealedUnderEveryNameItIsWrittenUnderAsync() {
    var leases = new ProtectedPayloadLeases(
      new SubjectKeyCache(new FakeSubjectKeyStore(), Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());
    var typeInfo = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(GeneratedProtectionRenamed));
    var person = new GeneratedProtectionRenamed(Guid.CreateVersion7(), "Ada Lovelace");

    string json;
    using (FormerNameWriting.DecideForTesting(isNeeded: true))
    using (leases.EnterForWrite(person)) {
      json = JsonSerializer.Serialize(person, typeInfo);
    }

    await Assert.That(json).DoesNotContain("Ada Lovelace");
    var written = JsonElement.Parse(json);
    await Assert.That(written.EnumerateObject().Select(static member => member.Name)).IsEquivalentTo(["PersonId", "CustomerId", "DisplayName", "FullName"]);
    await Assert.That(ProtectedEnvelopeJson.IsEnvelope(written.GetProperty("DisplayName"))).IsTrue();
    await Assert.That(ProtectedEnvelopeJson.IsEnvelope(written.GetProperty("FullName"))).IsTrue();
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(GeneratedProtectionRenamed), written)).IsEquivalentTo([person.PersonId]);
    object? read;
    using (leases.EnterForRead(typeof(GeneratedProtectionRenamed), json)) {
      read = JsonSerializer.Deserialize(json, typeInfo);
    }
    await Assert.That(read).IsEqualTo(person);
  }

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
