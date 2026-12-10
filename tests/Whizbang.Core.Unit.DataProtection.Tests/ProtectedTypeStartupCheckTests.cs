// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Unit.DataProtection.Tests;

/// <summary>
/// The subject key store startup check over this assembly's real generated registry (#2900): a service whose receptor
/// consumes a protected event, or returns one, fails start with no key store, though no perspective reads either.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyStoreStartupStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/ReceptorRegistryQueryGenerator.cs</code-under-test>
public class ProtectedTypeStartupCheckTests {
  [Test]
  public async Task TheGeneratedRegistry_ListsTheConsumedAndTheWrittenProtectedEventsAsync() {
    // The positive control: the names below are found by the same normalized lookup the step uses.
    await using var provider = _host();

    await Assert.That(provider.GetRequiredService<IConsumerRegistry>().FindConsumedMessage(TypeNameFormatter.Format(typeof(PatientAdmitted)))).IsNotNull();
    await Assert.That(provider.GetRequiredService<IAuthorRegistry>().GetWrittenMessageTypes()).Contains(TypeNameFormatter.Format(typeof(InvoiceIssued)));
    await Assert.That(ProtectedTypes.IsProtected(typeof(PatientAdmitted))).IsTrue();
    await Assert.That(ProtectedTypes.IsProtected(typeof(InvoiceIssued))).IsTrue();
  }

  [Test]
  public async Task AReceptorConsumingOrWritingAProtectedEvent_WithNoKeyStore_FailsStartAsync() {
    await using var provider = _host();

    var thrown = await Assert.That(async () => await _step(provider).ExecuteAsync(CancellationToken.None)).Throws<ProtectedDataException>();

    await Assert.That(thrown!.Message).Contains($"{nameof(PatientAdmitted)} (consumed)")
      .Because("a receptor-only consumer of a protected event cannot read it without keys");
    await Assert.That(thrown.Message).Contains($"{nameof(InvoiceIssued)} (written)")
      .Because("a receptor that returns a protected event cannot write it without keys");
    await Assert.That(thrown.Message).DoesNotContain(nameof(IssueInvoice));
  }

  [Test]
  public async Task WithAKeyStore_StartsAsync() {
    await using var provider = _host(services => services.AddWhizbangSubjectKeyStore(_ => new NoKeysStore()));

    var report = await _step(provider).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  public async Task AHostScopedToAnotherService_SkipsTheCheck_ThoughThisAssemblyIsLoadedAsync() {
    // Another service in the same process: this assembly's receptors are not its own, so neither are their types.
    var scope = ServiceAssemblyScope.Compute(["OtherService"], new Dictionary<string, ServiceAssemblyFacts> {
      ["OtherService"] = new("OtherService", true, []),
      [typeof(PatientAdmitted).Assembly.GetName().Name!] = new(typeof(PatientAdmitted).Assembly.GetName().Name!, true, []),
    });
    await using var provider = _host(services => services.AddSingleton(scope));

    var report = await _step(provider).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
  }

  private static ServiceProvider _host(Action<IServiceCollection>? configure = null) {
    var services = new ServiceCollection();
    configure?.Invoke(services);
    services.TryAddWhizbangDefaults();
    return services.BuildServiceProvider();
  }

  private static SubjectKeyStoreStartupStep _step(IServiceProvider provider) =>
    provider.GetServices<IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Single();

  /// <summary>A key store the check never asks: the step only needs one to be registered.</summary>
  private sealed class NoKeysStore : ISubjectKeyStore {
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
