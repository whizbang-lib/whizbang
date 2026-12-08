// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="SubjectKeyStoreStartupStep"/>: protected types with no key store fail start.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyStoreStartupStep.cs</code-under-test>
public class SubjectKeyStoreStartupStepTests {
  internal sealed record IndexedDocument(Guid OwnerId, string? Handle);

  private static readonly ProtectedIndexSlice _handles = new(Whizbang.Core.Attributes.DataClass.Other, "Handles");

  static SubjectKeyStoreStartupStepTests() {
    ProtectedTypes.RegisterDocument(typeof(IndexedDocument), static p => [((IndexedDocument)p).OwnerId], ["OwnerId"],
      [new ProtectedMember("Handle", _handles.DataClass, _handles.Purpose, 0) { Indexed = true }]);
  }

  [Test]
  public async Task WithAKeyStoreAndLeases_EveryIndexKeyAProtectedModelDeclares_IsLoaded_AndTheStepCompletesAsync() {
    var store = new FakeSubjectKeyStore();
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher()) { IndexKeyStore = store };
    var step = new SubjectKeyStoreStartupStep(store, new Reads([typeof(string)]), null, null) { Leases = leases };

    var report = await step.ExecuteAsync(CancellationToken.None);
    var calls = store.IndexKeyCalls;
    var key = leases.IndexKeyFor(_handles);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(key).IsNotNull();
    await Assert.That(store.IndexKeyCalls).IsEqualTo(calls).Because("the key was loaded at startup, so the lookup waits for nothing");
  }

  [Test]
  public async Task WithLeasesButNoKeyStore_NoIndexKeyIsLoadedAsync() {
    var store = new FakeSubjectKeyStore();
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher()) { IndexKeyStore = store };

    var report = await new SubjectKeyStoreStartupStep(null, new Reads([typeof(string)]), null, null) { Leases = leases }
      .ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(store.IndexKeyCalls).IsEqualTo(0);
  }
  [Test]
  public async Task ProtectedTypes_WithNoKeyStore_FailStart_NamingTheTypesAsync() {
    var step = new SubjectKeyStoreStartupStep(null, new Reads([typeof(GeneratedProtectionRegistered), typeof(string)]), null, null);

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None))
      .Throws<ProtectedDataException>().WithMessageContaining(nameof(GeneratedProtectionRegistered));
    await Assert.That(step.Descriptor.Name).IsEqualTo(SubjectKeyStoreStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.Blocking).IsTrue();
  }

  [Test]
  public async Task ProtectedTypes_WithAKeyStore_CompleteAsync() {
    var step = new SubjectKeyStoreStartupStep(new FakeSubjectKeyStore(), new Reads([typeof(GeneratedProtectionRegistered)]), null, null);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  public async Task NoProtectedTypes_IsSkipped_WithOrWithoutAStoreAsync() {
    var report = await new SubjectKeyStoreStartupStep(null, new Reads([typeof(string)]), null, null).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsNotNull();
  }

  [Test]
  public async Task Constructor_RefusesANullEventTypeProviderAsync() {
    await Assert.That(() => new SubjectKeyStoreStartupStep(null, null!, new Consumes([]), new Writes([]))).Throws<ArgumentNullException>();
  }

  // #2900: a service that consumes or writes a protected type without a perspective reading it fails start too.

  [Test]
  public async Task AConsumedProtectedType_WithNoKeyStore_FailsStart_NamingItAsConsumedAsync() {
    // The registry lists consumed types in the short wire form ("Type, Assembly"); the step must match it however the
    // runtime names the type (the versioned assembly-qualified name never equals it).
    var consumes = new Consumes([new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(GeneratedProtectionRegistered)), true)]);
    var step = new SubjectKeyStoreStartupStep(null, new Reads([]), consumes, new Writes([]));

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None))
      .Throws<ProtectedDataException>().WithMessageContaining($"{nameof(GeneratedProtectionRegistered)} (consumed)");
  }

  [Test]
  public async Task AWrittenProtectedType_WithNoKeyStore_FailsStart_NamingItAsWrittenAsync() {
    // Written in the versioned assembly-qualified form here: both sides are normalized, so a plain comparison against
    // the stored form would match nothing.
    var writes = new Writes([TypeNameFormatter.AssemblyQualifiedName(typeof(GeneratedProtectionRegistered))]);
    var step = new SubjectKeyStoreStartupStep(null, new Reads([]), new Consumes([]), writes);

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None))
      .Throws<ProtectedDataException>().WithMessageContaining($"{nameof(GeneratedProtectionRegistered)} (written)");
  }

  [Test]
  public async Task AProtectedTypeReadConsumedAndWritten_IsNamedOnce_WithEveryRoleAsync() {
    var name = TypeNameFormatter.Format(typeof(GeneratedProtectionRegistered));
    var step = new SubjectKeyStoreStartupStep(
      null, new Reads([typeof(GeneratedProtectionRegistered)]), new Consumes([new ConsumedMessageInfo(name, true)]), new Writes([name]));

    var thrown = await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None)).Throws<ProtectedDataException>();

    await Assert.That(thrown!.Message).Contains($"{nameof(GeneratedProtectionRegistered)} (read by a perspective, consumed and written)");
    await Assert.That(thrown.Message.Split(nameof(GeneratedProtectionRegistered)).Length - 1).IsEqualTo(1);
  }

  [Test]
  public async Task NothingProtectedConsumedWrittenOrRead_IsSkipped_EvenWithProtectedTypesLoadedInTheProcessAsync() {
    // Another service in the same process may consume a protected type; this one answers only for its own.
    await Assert.That(ProtectedTypes.IsProtected(typeof(GeneratedProtectionRegistered))).IsTrue();
    var step = new SubjectKeyStoreStartupStep(
      null, new Reads([typeof(string)]),
      new Consumes([new ConsumedMessageInfo(TypeNameFormatter.Format(typeof(string)), false)]),
      new Writes([TypeNameFormatter.Format(typeof(int))]));

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
  }

  [Test]
  public async Task AnUnknownWrittenSet_AndNoConsumerRegistry_CheckWhatIsKnownAsync() {
    // An author registry that cannot say what is written leaves writes to the per-message refusal.
    var skipped = await new SubjectKeyStoreStartupStep(null, new Reads([]), null, new Writes(null)).ExecuteAsync(CancellationToken.None);
    var readOnly = new SubjectKeyStoreStartupStep(null, new Reads([typeof(GeneratedProtectionRegistered)]), null, null);

    await Assert.That(skipped.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(async () => await readOnly.ExecuteAsync(CancellationToken.None))
      .Throws<ProtectedDataException>().WithMessageContaining($"{nameof(GeneratedProtectionRegistered)} (read by a perspective)");
  }

  [Test]
  public async Task ConsumedOrWrittenProtectedTypes_WithAKeyStore_CompleteAsync() {
    var name = TypeNameFormatter.Format(typeof(GeneratedProtectionRegistered));
    var consumed = new SubjectKeyStoreStartupStep(new FakeSubjectKeyStore(), new Reads([]), new Consumes([new ConsumedMessageInfo(name, true)]), new Writes([]));
    var written = new SubjectKeyStoreStartupStep(new FakeSubjectKeyStore(), new Reads([]), new Consumes([]), new Writes([name]));

    await Assert.That((await consumed.ExecuteAsync(CancellationToken.None)).Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That((await written.ExecuteAsync(CancellationToken.None)).Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  /// <summary>The message types a service consumes, as the consumer registry lists them; its predicate answers nothing.</summary>
  private sealed class Consumes(IReadOnlyList<ConsumedMessageInfo> consumed) : IConsumerRegistry {
    public bool HasAnyConsumer(string messageType) => false;
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => consumed;
  }

  /// <summary>The message types a service writes, as the author registry lists them; null when it cannot say.</summary>
  private sealed class Writes(IReadOnlyList<string>? written) : IAuthorRegistry {
    public IReadOnlyList<string>? GetWrittenMessageTypes() => written;
  }

  /// <summary>The event types a service reads, as its generated provider lists them.</summary>
  private sealed class Reads(IReadOnlyList<Type> types) : IEventTypeProvider {
    public IReadOnlyList<Type> GetEventTypes() => types;
  }
}
