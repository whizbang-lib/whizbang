// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Covers <see cref="MessageUpcasterPipeline.ExtraInputTypeNamesFor"/>'s "target not requested" skip —
/// the sibling <c>MessageUpcasterPipelineTests</c> only exercises the matching (overlap) case for this
/// name-based overload; the equivalent non-match case is covered only for its
/// <see cref="MessageUpcasterPipeline.ExtraInputTypesFor"/> <see cref="Type"/>-based twin.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/MessageUpcasterPipeline.cs</code-under-test>
public class MessageUpcasterPipelineCoverageTests {
#pragma warning disable WHIZ009
  public record OrderV1Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
  }

  public record OrderV2Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
  }

  public record OrderV3Event : IEvent {
    [StreamId] public Guid StreamId { get; set; }
  }
#pragma warning restore WHIZ009

  private sealed class V1ToV2Upcaster : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(OrderV1Event)];
    public IReadOnlyList<Type> TargetTypes => [typeof(OrderV2Event)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is OrderV1Event;
    public IEvent Upcast(IEvent storedEvent) => new OrderV2Event { StreamId = ((OrderV1Event)storedEvent).StreamId };
  }

  [Test]
  public async Task ExtraInputTypeNamesFor_TargetNotRequested_ReturnsEmptyAsync() {
    // If the "no overlap -> continue" branch regressed to always widening, every rebuild/read-seam
    // scope would pull in this upcaster's source type even for callers who never asked for its
    // target — silently widening every unrelated perspective's stream scan.
    var pipeline = new MessageUpcasterPipeline([new V1ToV2Upcaster()]);

    var names = pipeline.ExtraInputTypeNamesFor([TypeNameFormatter.Format(typeof(OrderV3Event))]);

    await Assert.That(names.Count).IsEqualTo(0);
  }
}
