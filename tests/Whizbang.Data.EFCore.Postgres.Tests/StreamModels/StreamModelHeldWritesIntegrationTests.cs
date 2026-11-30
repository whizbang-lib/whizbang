// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// Fold on read (#2640) across held writes (#2653), against real PostgreSQL: a receptor's outbox writes are held until it
/// returns, so a receptor that writes to its own stream and then reads it sees its write only because the fold reads
/// what the open units of work hold, its own and every unit it runs inside. A refusal drops the held writes, and the read
/// before it wrote nothing. No perspective worker runs, so nothing but the fold ever sees an event.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PendingStreamEvents.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CommandRefusal.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#pending-events</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamModelHeldWritesIntegrationTests : EFCoreTestBase {
  [Test]
  public async Task AReceptorThatPublishesToItsStream_ThenReadsIt_SeesWhatItPublishedAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    var probe = new HeldReadProbe();
    await using var provider = _compose(probe);
    var listId = TrackedGuid.New().Value;
    await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRow { ListId = listId, Row = "a" });

    await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRowAndRead { ListId = listId, Row = "b" });

    await Assert.That(probe.ReadsOf(listId)).Count().IsEqualTo(1);
    await Assert.That(probe.ReadsOf(listId)[0]).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the read folds the committed event and then the event the receptor's own unit still holds");
    await Assert.That(await _eventTypesOfAsync(listId)).IsEquivalentTo([nameof(RowAdded), nameof(RowAdded)])
      .Because("the held write is written once the receptor returns");
  }

  [Test]
  public async Task ANestedLocalInvoke_ReadsTheStreamTheOuterReceptorPublishedTo_AndSeesTheOutersEventAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    var probe = new HeldReadProbe();
    await using var provider = _compose(probe);
    var listId = TrackedGuid.New().Value;

    await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRowThenReadNested { ListId = listId, Row = "a" });

    await Assert.That(probe.ReadsOf(listId)).Count().IsEqualTo(1);
    await Assert.That(probe.ReadsOf(listId)[0]).IsEquivalentTo(["a"])
      .Because("the outer receptor holds its event while the nested one runs, and both are the same open work");
    await Assert.That(await _eventTypesOfAsync(listId)).IsEquivalentTo([nameof(RowAdded)])
      .Because("the nested invoke hands the held event back to the outer unit, which writes it once");
  }

  [Test]
  public async Task AnInboxDeliveredCommand_ReadThenRefused_WritesNothingButTheRefusalAsync() {
    var probe = new HeldReadProbe();
    // The delivery carries no caller's scope; what is under test is the refusal, not the security gate
    await using var provider = StreamModelHost.Compose(CreateDbContext, services => services
      .AddSingleton(probe)
      .Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }))
      // ...nor any tenant, so its stream model read is across scopes (#2674)
      .Configure<Whizbang.Core.Configuration.WhizbangCoreOptions>(o => o.DefaultQueryScope = Whizbang.Core.Lenses.QueryScope.Global));
    var listId = TrackedGuid.New().Value;
    var envelope = new MessageEnvelope<AddRowThenRefuse> {
      MessageId = MessageId.New(),
      Payload = new AddRowThenRefuse { ListId = listId, Row = "a" },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
    };

    await using (var scope = provider.CreateAsyncScope()) {
      // The stage an inbox delivery runs a receptor declared without [FireAt] at; a refusal ends it without throwing
      await scope.ServiceProvider.GetRequiredService<IReceptorInvoker>().InvokeAsync(envelope, LifecycleStage.PostInboxDetached);
    }

    await Assert.That(probe.ReadsOf(listId)).Count().IsEqualTo(1);
    await Assert.That(probe.ReadsOf(listId)[0]).IsEquivalentTo(["a"])
      .Because("the read before the refusal saw the event the receptor held");
    await Assert.That(await _eventTypesOfAsync(listId)).IsEmpty()
      .Because("the refusal drops the event the receptor held, and the read wrote nothing");
    await Assert.That(await _outboxTypesAsync()).IsEquivalentTo([TypeNameFormatter.AssemblyQualifiedName(typeof(CommandRefused))])
      .Because("the refusal event is the only thing the refused command sends");
    await _assertNoRowAsync(provider, listId);
  }

  [Test]
  public async Task ALocalCaller_ReadThenRefused_GetsTheRefusalAndNothingIsWrittenAsync() {
    // The stream model applies the caller's scope (#2674), so the commands are sent as one tenant's caller.
    using var caller = StreamModelHost.AsTenant("tenant-a");
    var probe = new HeldReadProbe();
    await using var provider = _compose(probe);
    var listId = TrackedGuid.New().Value;

    var refused = await Assert.ThrowsAsync<CommandRefusedException>(async () =>
      await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRowThenRefuse { ListId = listId, Row = "a" }));

    await Assert.That(refused!.Code).IsEqualTo(AddRowThenRefuseReceptor.CODE);
    await Assert.That(probe.ReadsOf(listId)[0]).IsEquivalentTo(["a"]);
    await Assert.That(await _eventTypesOfAsync(listId)).IsEmpty();
    await Assert.That(await _outboxTypesAsync()).IsEmpty()
      .Because("a local caller is told by the exception, so nothing is sent");
    await _assertNoRowAsync(provider, listId);
  }

  private ServiceProvider _compose(HeldReadProbe probe) =>
    StreamModelHost.Compose(CreateDbContext, services => services.AddSingleton(probe));

  private async Task<List<string>> _eventTypesOfAsync(Guid streamId) {
    await using var dbContext = CreateDbContext();
    var types = await dbContext.Events.AsNoTracking().Where(e => e.StreamId == streamId).OrderBy(e => e.Version)
      .Select(e => e.EventType).ToListAsync();
    return [.. types.Select(t => t.Split(',')[0].Split('.')[^1])];
  }

  private async Task<List<string>> _outboxTypesAsync() {
    await using var dbContext = CreateDbContext();
    return await dbContext.Outbox.AsNoTracking().Select(m => m.MessageType).ToListAsync();
  }

  private static async Task _assertNoRowAsync(ServiceProvider provider, Guid listId) {
    await using var scope = provider.CreateAsyncScope();
    var stored = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RowList>>().GetByStreamIdAsync(listId);
    await Assert.That(stored).IsNull().Because("a read is a fold in memory: it writes no row");
  }
}
