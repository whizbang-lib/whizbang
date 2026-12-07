// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="ProtectedPayloadLeases"/>, the pipeline's one way to resolve a payload's keys.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
public class ProtectedPayloadLeasesTests {
  internal sealed record Patient(Guid PatientId, string? Diagnosis);

  internal sealed record Plain(Guid Id);

  static ProtectedPayloadLeasesTests() {
    ProtectedTypes.Register(typeof(Patient), static p => [ProtectedTypes.SubjectIdOf(((Patient)p).PatientId)], ["PatientId"],
      [new ProtectedMember("Diagnosis", DataClass.Health, null, 0)]);
  }

  private static (ProtectedPayloadLeases Leases, FakeSubjectKeyStore Store) _leases() {
    var store = new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    return (new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()), store);
  }

  [Test]
  public async Task From_AServiceWithLeasesRegistered_GetsThem_AndOneWithNone_GetsTheRefusingLeasesAsync() {
    var (leases, _) = _leases();
    await using var registered = new ServiceCollection().AddSingleton(leases).BuildServiceProvider();
    await using var bare = new ServiceCollection().BuildServiceProvider();

    await Assert.That(ProtectedPayloadLeases.From(registered)).IsSameReferenceAs(leases);
    await Assert.That(ProtectedPayloadLeases.From(bare)).IsSameReferenceAs(ProtectedPayloadLeases.None);
    await Assert.That(() => ProtectedPayloadLeases.From(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task APayloadWithNothingProtected_GetsTheEmptyLease_WithoutTouchingTheStoreAsync() {
    var (leases, store) = _leases();

    var write = await leases.AcquireForWriteAsync(new Plain(Guid.CreateVersion7()));
    var nullWrite = await leases.AcquireForWriteAsync(null);
    var read = await leases.AcquireForReadAsync(typeof(Plain), """{"Id":"x"}""");
    var unresolved = await leases.AcquireForReadAsync(null, "{}");

    await Assert.That(write).IsSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(nullWrite).IsSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(read).IsSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(unresolved).IsSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(store.Requested.Count).IsEqualTo(0);
    using (ProtectedPayloadLease.None.Enter()) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }
    await ProtectedPayloadLease.None.DisposeAsync();
    _disposeSynchronously(ProtectedPayloadLease.None);
  }

  [Test]
  public async Task AProtectedPayload_WithNoKeyStore_FailsNamingTheTypeAsync() {
    await Assert.That(async () => await ProtectedPayloadLeases.None.AcquireForWriteAsync(new Patient(Guid.CreateVersion7(), "x")))
      .Throws<ProtectedDataException>().WithMessageContaining(nameof(Patient));
    await Assert.That(async () => await ProtectedPayloadLeases.None.AcquireForReadAsync(typeof(Patient), "{}"))
      .Throws<ProtectedDataException>().WithMessageContaining(nameof(Patient));
  }

  [Test]
  public async Task Write_CreatesThePayloadsKeys_AndEnteringMakesThemCurrentUntilDisposedAsync() {
    var (leases, store) = _leases();
    var patient = Guid.CreateVersion7();

    await using (var lease = await leases.AcquireForWriteAsync(new Patient(patient, "flu"))) {
      using (lease.Enter()) {
        await Assert.That(SubjectKeyLeaseScope.IsEntered).IsTrue();
      }
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    }

    await Assert.That(store.GetOrCreateManyCalls).IsEqualTo(1);
    await Assert.That(store.Held).Contains(new SubjectKeyRef(patient, DataClass.Health));
  }

  [Test]
  public async Task Read_TakesTheSubjectsFromThePayloads_AndHoldsOneLeaseForTheBatchAsync() {
    var (leases, store) = _leases();
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    var batch = new (Type?, JsonElement)[] {
      (typeof(Patient), JsonElement.Parse($$"""{"PatientId":"{{first}}"}""")),
      (typeof(Patient), JsonElement.Parse($$"""{"PatientId":"{{second}}"}""")),
      (typeof(Plain), JsonElement.Parse("{}")),
      (null, JsonElement.Parse("{}")),
    };

    await using var lease = await leases.AcquireForReadAsync(batch);

    await Assert.That(store.GetManyCalls).IsEqualTo(1);
    await Assert.That(store.Requested[0]).IsEquivalentTo(
      [new SubjectKeyRef(first, DataClass.Health), new SubjectKeyRef(second, DataClass.Health)]);
  }

  [Test]
  public async Task Read_ABatchWithNothingProtected_IsTheEmptyLease_AndANullBatchIsRefusedAsync() {
    var (leases, _) = _leases();

    var lease = await leases.AcquireForReadAsync([(typeof(Plain), JsonElement.Parse("{}"))]);

    await Assert.That(lease).IsSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(async () => await leases.AcquireForReadAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await leases.AcquireForReadAsync(typeof(Patient), null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Read_OnePayloadsJson_HoldsTheKeysItsSubjectsHaveAsync() {
    var (leases, store) = _leases();
    var patient = Guid.CreateVersion7();
    await (await leases.AcquireForWriteAsync(new Patient(patient, "flu"))).DisposeAsync();

    await using var lease = await leases.AcquireForReadAsync(typeof(Patient), $$"""{"PatientId":"{{patient}}"}""");

    await Assert.That(lease).IsNotSameReferenceAs(ProtectedPayloadLease.None);
    await Assert.That(store.GetManyCalls).IsEqualTo(0).Because("the write just cached the key");
    using (lease.Enter()) {
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsTrue();
    }
  }

  [Test]
  public async Task Read_ABatchWithAProtectedPayload_AndNoKeyStore_FailsAsync() {
    await Assert.That(async () => await ProtectedPayloadLeases.None.AcquireForReadAsync([(typeof(Patient), JsonElement.Parse("{}"))]))
      .Throws<ProtectedDataException>();
  }

  [Test]
  public async Task Constructor_RefusesANullCipherAsync() {
    await Assert.That(() => new ProtectedPayloadLeases(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Lease_DisposedTwice_ReleasesOnceAsync() {
    var (leases, _) = _leases();
    var lease = await leases.AcquireForWriteAsync(new Patient(Guid.CreateVersion7(), "x"));

    await lease.DisposeAsync();
    await lease.DisposeAsync();

    await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
  }

  // The serializers' synchronous path releases a lease with Dispose.
  private static void _disposeSynchronously(ProtectedPayloadLease lease) => lease.Dispose();
}
