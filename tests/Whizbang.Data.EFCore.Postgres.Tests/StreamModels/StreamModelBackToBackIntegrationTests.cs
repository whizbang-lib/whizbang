// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// The issue's scenario end to end (#2640), against real PostgreSQL: command receptors that enforce a limit on a
/// stream's rows read the stream through IStreamModel, and commands are sent back to back through the dispatcher with no
/// wait between them. No perspective worker runs, so the stored row never moves: every check sees the earlier commands'
/// events only because the read folds them from the event store. That is the strongest form of "the perspective has not
/// applied them yet", and it is deterministic by construction.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamModelBackToBackIntegrationTests : EFCoreTestBase {
  [Test]
  public async Task RemoveRowThenAddRow_SentBackToBackAtTheLimit_BothSucceedAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;

    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "b" });
    await dispatcher.SendAsync(new RemoveRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "c" });

    await using var scope = provider.CreateAsyncScope();
    var stored = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RowList>>().GetByStreamIdAsync(listId);
    await Assert.That(stored).IsNull()
      .Because("no perspective worker runs: the row the perspective writes was never written, so only the fold saw the events");
    var folded = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    await Assert.That(folded!.Rows).IsEquivalentTo(["b", "c"]);
  }

  [Test]
  public async Task AnAddPastTheLimit_SentRightAfterTheAddsThatReachedIt_IsRefusedAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "b" });

    var refused = await Assert.ThrowsAsync<InvalidOperationException>(
      async () => await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "c" }));

    await Assert.That(refused!.Message).Contains("already holds");
  }

  [Test]
  public async Task AnUpdateOfARowAddedRightBefore_SeesTheRowAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    await using var provider = _compose();
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;

    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    await dispatcher.SendAsync(new RemoveRow { ListId = listId, Row = "a" });

    await using var scope = provider.CreateAsyncScope();
    var folded = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    await Assert.That(folded!.Rows).IsEmpty();
  }

  private ServiceProvider _compose() => StreamModelHost.Compose(CreateDbContext);
}
