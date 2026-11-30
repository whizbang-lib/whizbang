// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Perspectives.RunnerBase;
using Whizbang.Core.Unit.Perspectives.Tests.Generated;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The generated registration of the fold on read (#2640), end to end over this assembly's own generated runner: the
/// perspective runner registration registers IStreamModel of a single-stream perspective's model, scoped, and the model
/// it resolves folds the stream with the generated Apply. Nothing is wired by hand.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerRegistryGenerator.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#registration</docs>
public class StreamModelRegistrationTests {
  [Test]
  public async Task AddPerspectiveRunners_RegistersTheStreamModelOfASingleStreamPerspective_ScopedAsync() {
    var services = new ServiceCollection();

    services.AddPerspectiveRunners();

    var registered = services.Where(d => d.ServiceType == typeof(IStreamModel<RbModel>)).ToList();
    await Assert.That(registered).Count().IsEqualTo(1);
    await Assert.That(registered[0].Lifetime).IsEqualTo(ServiceLifetime.Scoped);
  }

  [Test]
  public async Task TheRegisteredStreamModel_FoldsTheStreamWithTheGeneratedApplyAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IEventStore>(harness.Events);
    services.AddSingleton<IPerspectiveStore<RbModel>>(harness.Rows);
    services.AddPerspectiveRunners();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    // The registration is under test, not the caller's scope (#2674), so the read is across scopes.
    var model = await scope.ServiceProvider.GetRequiredService<IStreamModel<RbModel>>().GetUnscopedAsync(harness.StreamId);

    await Assert.That(model!.Marks).IsEqualTo("ao");
    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
  }
}
