// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="SubjectKeyStoreStartupStep"/>: protected types with no key store fail start.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyStoreStartupStep.cs</code-under-test>
public class SubjectKeyStoreStartupStepTests {
  [Test]
  public async Task ProtectedTypes_WithNoKeyStore_FailStart_NamingTheTypesAsync() {
    var step = new SubjectKeyStoreStartupStep(null, new Reads([typeof(GeneratedProtectionRegistered), typeof(string)]));

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None))
      .Throws<ProtectedDataException>().WithMessageContaining(nameof(GeneratedProtectionRegistered));
    await Assert.That(step.Descriptor.Name).IsEqualTo(SubjectKeyStoreStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.Blocking).IsTrue();
  }

  [Test]
  public async Task ProtectedTypes_WithAKeyStore_CompleteAsync() {
    var step = new SubjectKeyStoreStartupStep(new FakeSubjectKeyStore(), new Reads([typeof(GeneratedProtectionRegistered)]));

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  public async Task NoProtectedTypes_IsSkipped_WithOrWithoutAStoreAsync() {
    var report = await new SubjectKeyStoreStartupStep(null, new Reads([typeof(string)])).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsNotNull();
  }

  [Test]
  public async Task Constructor_RefusesANullEventTypeProviderAsync() {
    await Assert.That(() => new SubjectKeyStoreStartupStep(null, null!)).Throws<ArgumentNullException>();
  }

  /// <summary>The event types a service reads, as its generated provider lists them.</summary>
  private sealed class Reads(IReadOnlyList<Type> types) : IEventTypeProvider {
    public IReadOnlyList<Type> GetEventTypes() => types;
  }
}
