// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Perspectives.RunnerBase;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The stream model's read records the stream version on the open handling (#2659), so the handling's first append to the
/// stream names it with nothing for the receptor to remember. A read outside any handling reads no version: nothing would
/// carry it to an append.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
public class StreamModelStreamVersionTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task GetAsync_InAnOpenUnitOfWork_TheUnitsNextEventOnTheStreamNamesTheVersionReadAsync() {
    var fold = new StreamModelScopeTests.OptionsFold { Version = 5 };
    var streamModel = new StreamModel<RbModel>(fold, _globalScope());

    using var reads = StreamReads.Begin();
    _ = await streamModel.GetAsync(_stream);

    await Assert.That(fold.Options[0].ReadsStreamVersion).IsTrue();
    await Assert.That(StreamReads.Current!.Stamp(_event()).ExpectedStreamVersion).IsEqualTo(5L);
  }

  [Test]
  public async Task GetUnscopedAsync_InAnOpenUnitOfWork_RecordsTheVersionTooAsync() {
    var fold = new StreamModelScopeTests.OptionsFold { Version = 2 };
    var streamModel = new StreamModel<RbModel>(fold, new ServiceCollection().BuildServiceProvider());

    using var reads = StreamReads.Begin();
    _ = await streamModel.GetUnscopedAsync(_stream);

    await Assert.That(fold.Options[0].ReadsStreamVersion).IsTrue();
    await Assert.That(StreamReads.Current!.Stamp(_event()).ExpectedStreamVersion).IsEqualTo(2L);
  }

  [Test]
  public async Task GetAsync_OutsideAHandling_ReadsNoVersionAsync() {
    var fold = new StreamModelScopeTests.OptionsFold { Version = 5 };
    var streamModel = new StreamModel<RbModel>(fold, _globalScope());

    _ = await streamModel.GetAsync(_stream);

    await Assert.That(fold.Options[0].ReadsStreamVersion).IsFalse()
      .Because("an append outside a unit of work is written as it is emitted, and nothing would carry the version to it");
  }

  [Test]
  public async Task GetAsync_AFoldThatAnswersNoVersion_RecordsNoneAsync() {
    var fold = new StreamModelScopeTests.OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _globalScope());

    using var reads = StreamReads.Begin();
    _ = await streamModel.GetAsync(_stream);

    await Assert.That(StreamReads.Current!.Stamp(_event()).ExpectedStreamVersion).IsNull();
  }

  private static ServiceProvider _globalScope() =>
    new ServiceCollection()
      .AddSingleton(Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global }))
      .BuildServiceProvider();

  private static OutboxMessage _event() => new() {
    MessageId = TrackedGuid.New().Value,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "envelope",
    MessageType = TypeNameFormatter.Format(typeof(RbMarked)),
    StreamId = _stream,
    IsEvent = true,
  };
}
