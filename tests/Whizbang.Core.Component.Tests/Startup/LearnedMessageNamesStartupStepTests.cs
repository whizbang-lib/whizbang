// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// #3375: a service that restarts reads what it stored under a name another service gave its message. No build lists such a
/// name, so a start reads them back before it reads a message.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Core/Startup/LearnedMessageNamesStartupStep.cs</code-under-test>
public class LearnedMessageNamesStartupStepTests {
  private sealed record CrateSentOnce;
  private sealed record CrateSent;

  [Test]
  public async Task AStart_ReadsBackTheNamesThatWereKept_AsTheTypeTheyWereReadAsAsync() {
    var resolver = JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!;
    foreach (var (type, version) in new[] { (typeof(CrateSentOnce), 1), (typeof(CrateSent), 2) }) {
      JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(type), type, resolver);
      MessageContracts.Registered.Register(type, version, "crates/sent");
    }
    LearnedMessageName kept(Type type) => new($"Shop.Crates.Renamed{Guid.CreateVersion7():N}, Shop.Contracts", "crates/sent", TypeNameFormatter.Format(type));
    var (older, newer) = (kept(typeof(CrateSentOnce)), kept(typeof(CrateSent)));
    var gone = new LearnedMessageName($"Shop.Crates.Gone{Guid.CreateVersion7():N}, Shop.Contracts", "crates/nobody-has-it", "Shop.Crates.Gone, Shop");
    var ours = new LearnedMessageName(TypeNameFormatter.Format(typeof(CrateSent)), "crates/sent", TypeNameFormatter.Format(typeof(CrateSentOnce)));
    var coordinator = new KeepingCoordinator { Names = [older, newer, gone, ours] };

    var report = await _step(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(StoredTypeResolver.TryResolve(older.Name, out var type1) ? type1 : null).IsEqualTo(typeof(CrateSentOnce));
    await Assert.That(StoredTypeResolver.TryResolve(newer.Name, out var type2) ? type2 : null).IsEqualTo(typeof(CrateSent));
    await Assert.That(StoredTypeResolver.TryResolve(gone.Name, out _)).IsFalse();
    await Assert.That(coordinator.Kept).IsEquivalentTo([older, newer])
      .Because("what came to apply the type since is registered for them too, and a name this build has needs no help");
  }

  [Test]
  public async Task AStart_WithNothingKept_WritesNothingAsync() {
    var coordinator = new KeepingCoordinator();

    await Assert.That((await _step(coordinator).ExecuteAsync(CancellationToken.None)).Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(coordinator.Kept).IsEmpty();
  }

  [Test]
  public async Task AHostWithoutAStore_SkipsItAsync() =>
    await Assert.That((await _step(coordinator: null).ExecuteAsync(CancellationToken.None)).Outcome).IsEqualTo(StartupStepOutcome.Skipped);

  [Test]
  public async Task ItRuns_OnEveryInstance_AfterTheSchemaIsThere_AndBeforeItIsReadyAsync() {
    var descriptor = _step(coordinator: null).Descriptor;

    await Assert.That(descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE]);
    await Assert.That(descriptor.RequiredCapability).IsEqualTo(StartupCapabilities.EVERY_INSTANCE);
    await Assert.That(descriptor.Blocking).IsTrue();
  }

  private static LearnedMessageNamesStartupStep _step(IWorkCoordinator? coordinator) {
    var services = new ServiceCollection();
    if (coordinator is not null) {
      services.AddScoped(_ => coordinator);
    }
    return new(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
  }

  private sealed class KeepingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public IReadOnlyList<LearnedMessageName> Names { get; init; } = [];
    public List<LearnedMessageName> Kept { get; } = [];

    public Task<IReadOnlyList<LearnedMessageName>> GetLearnedMessageNamesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Names);

    public Task KeepLearnedMessageNamesAsync(IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken = default) {
      Kept.AddRange(names);
      return Task.CompletedTask;
    }
  }
}
