// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// <para>
/// Tests for ReceptorRegistryQueryGenerator — emits a static class that the receive boundary
/// uses to decide whether a message has any consumer (handler / perspective / lifecycle
/// receptor / tagged-notification attribute) without runtime reflection. See
/// plans/pump-then-process.md slice 1.
/// </para>
/// <para>
/// Locked invariants:
/// - HasReceptors(stage, type) → true iff a receptor with [FireAt(stage)] for that type is registered
/// - HasInboxHandler(type)     → true iff any IReceptor&lt;T,...&gt; or IReceptor&lt;T&gt; is registered
/// - HasAnyConsumer(type)      → true iff handler / perspective / lifecycle receptor / tag-attribute exists
/// </para>
/// </summary>
[Category("SourceGenerators")]
[Category("ReceptorRegistryQuery")]
public class ReceptorRegistryQueryGeneratorTests {

  // ===== HasInboxHandler =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithInboxHandler_HasInboxHandlerReturnsTrueAsync() {
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }
public record OrderCreated : IEvent { public string OrderId { get; init; } = string.Empty; }

public class OrderReceptor : IReceptor<CreateOrder, OrderCreated> {
  public ValueTask<OrderCreated> HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.FromResult(new OrderCreated { OrderId = message.OrderId });
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // The registration must list the inbox handler type in the contribution it
    // registers with AssemblyRegistry<ReceptorRegistryContribution>.
    var inboxHandlersRegion = _extractRegion(generated!, "InboxHandlerTypes");
    await Assert.That(inboxHandlersRegion).Contains("MyApp.CreateOrder");
    // The registration class is the new shape (post-2026-05-06 redesign)
    await Assert.That(generated).Contains("WhizbangReceptorRegistryQueryRegistration");
    await Assert.That(generated).Contains("AssemblyRegistry<ReceptorRegistryContribution>.Register");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NoInboxHandlerForType_HasInboxHandlerReturnsFalseAsync() {
    // Type exists but no IReceptor for it
    const string source = @"
using Whizbang.Core;

namespace MyApp;

public record OrphanCommand : ICommand { public string Id { get; init; } = string.Empty; }
";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // The orphan type must NOT appear in any of the contribution's lists.
    await Assert.That(generated).DoesNotContain("OrphanCommand");
  }

  // ===== HasReceptors (lifecycle stages) =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithFireAtPreInboxInline_HasReceptorsReturnsTrueForPreInboxInlineAsync() {
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace MyApp;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }

[FireAt(LifecycleStage.PreInboxInline)]
public class PreInboxAuditReceptor : IReceptor<CreateOrder> {
  public ValueTask HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // Per-stage StageTypes dictionary populated for PreInboxInline with CreateOrder.
    await Assert.That(generated).Contains("LifecycleStage.PreInboxInline");
    await Assert.That(generated).Contains("MyApp.CreateOrder");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NoLifecycleReceptors_HasReceptorsReturnsFalseAsync() {
    // Direct handler, no [FireAt] → should NOT be marked as PreInbox/PostInbox lifecycle
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }

public class OrderReceptor : IReceptor<CreateOrder> {
  public ValueTask HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // The PreInboxInline stage's array should NOT contain CreateOrder for this case
    // (the receptor is a direct handler, not a PreInbox lifecycle receptor). We check by
    // extracting the slice of the source between LifecycleStage.PreInboxInline and the
    // following stage marker (or the end of the StageTypes block).
    var preInboxSlice = _extractStageArrayLiteral(generated!, "PreInboxInline");
    await Assert.That(preInboxSlice).DoesNotContain("CreateOrder");
  }

  // ===== HasAnyConsumer — covers handler / perspective / tag-attribute =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithPerspectiveOnly_HasAnyConsumerReturnsTrueAsync() {
    const string source = @"
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace MyApp;

public record OrderCreated : IEvent { public string OrderId { get; init; } = string.Empty; }
public record OrderModel { public string Id { get; set; } = string.Empty; }

public class OrderProjection : IPerspectiveFor<OrderModel, OrderCreated> {
  public ApplyResult<OrderModel> Apply(OrderModel current, OrderCreated @event)
    => ApplyResult<OrderModel>.Update(new OrderModel { Id = @event.OrderId });
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // OrderCreated is consumed by a perspective even with no receptor — the contribution's
    // AnyConsumerTypes array must include it.
    var anyConsumerRegion = _extractRegion(generated!, "AnyConsumerTypes");
    await Assert.That(anyConsumerRegion).Contains("MyApp.OrderCreated");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ReceptorAtPostAllPerspectives_HasAnyConsumerReturnsTrueAsync() {
    // Regression lock: a receptor at a stage outside _exposedStages (e.g.
    // PostAllPerspectivesDetached — used by a consumer's notification-tag hook) MUST still register the
    // message type as a consumer. Without this, the slice 3 drop-gate at the receive boundary
    // would silently drop messages whose only consumer is at PostAllPerspectives or
    // PostLifecycle — losing tag notifications for cross-service events. The bug existed
    // pre-fix because anyConsumerTypes was built only from inboxHandlers + the 4 exposed
    // stage HashSets; receptors at non-exposed stages slipped through.
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;

namespace MyApp;

public record OrderUpdated : IEvent { public string OrderId { get; init; } = string.Empty; }

[FireAt(LifecycleStage.PostAllPerspectivesDetached)]
public class TagNotificationHook : IReceptor<OrderUpdated> {
  public ValueTask HandleAsync(OrderUpdated message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var consumerRegion = _extractRegion(generated!, "AnyConsumerTypes");
    await Assert.That(consumerRegion).Contains("MyApp.OrderUpdated")
      .Because("A receptor at any lifecycle stage — including stages outside _exposedStages — must register its message type into the contribution's AnyConsumerTypes. Otherwise the drop-gate silently loses messages.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithCompositeEvent_HasAnyConsumerReturnsTrueAsync() {
    // A composite event is CONSUMED by the dispatch-time fan-out seam (Phase A of
    // plans/composite-events-turnkey.md): the receive boundary must NOT drop it as
    // unsubscribed. Today the only consumers the generator recognizes are receptors,
    // perspectives, and tag attributes — none of which a bare ICompositeEvent has. So
    // without explicit composite recognition the drop-gate (HasAnyConsumer) silently
    // discards the composite before it can fan out. This locks composites into
    // AnyConsumerTypes so they survive to the dispatch seam.
    const string source = @"
using System.Collections.Generic;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;

namespace MyApp;

public record InnerCreated : IEvent { public string Id { get; init; } = string.Empty; }

public record BulkImportComposite : ICompositeEvent {
  public IEnumerable<IMessage> InnerEvents => new IMessage[0];
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var consumerRegion = _extractRegion(generated!, "AnyConsumerTypes");
    await Assert.That(consumerRegion).Contains("MyApp.BulkImportComposite")
      .Because("A composite event is consumed by the dispatch-time fan-out seam; it must register as a consumer so the receive-boundary drop-gate doesn't discard it before fan-out.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AbstractCompositeBase_NotRegisteredAsConsumerAsync() {
    // The abstract CompositeEventBase is never dispatched — only concrete derived composites are.
    // It must be skipped so it doesn't pollute AnyConsumerTypes with a type that can never arrive.
    const string source = @"
using System.Collections.Generic;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;

namespace MyApp;

public abstract class AbstractComposite : ICompositeEvent {
  public IEnumerable<IMessage> InnerEvents => new IMessage[0];
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).DoesNotContain("AbstractComposite")
      .Because("The abstract composite base is never dispatched and must not be registered as a consumer.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithCollectiveEvent_HasAnyConsumerReturnsTrueAsync() {
    // A collective event is CONSUMED by the perspective worker's __collective__ sink (a
    // [CollectiveApplyFor] handler), not a receptor or perspective. Without explicit recognition the
    // inbox/receive drop-gate (HasAnyConsumer) discards it as unsubscribed BEFORE it is stored and routed
    // (migration 061) — so the collective apply never runs. This locks concrete collective events into
    // AnyConsumerTypes so they survive to the sink.
    const string source = @"
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace MyApp;

public record ArchiveAllCollective : CollectiveEventBase { }";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var consumerRegion = _extractRegion(generated!, "AnyConsumerTypes");
    await Assert.That(consumerRegion).Contains("MyApp.ArchiveAllCollective")
      .Because("A collective event is consumed by the __collective__ sink; it must register as a consumer so the inbox drop-gate doesn't discard it before it is stored and routed.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AbstractCollectiveBase_NotRegisteredAsConsumerAsync() {
    // The abstract collective base is never dispatched — only concrete derived collective events are.
    const string source = @"
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace MyApp;

public abstract record AbstractCollective : CollectiveEventBase { }";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).DoesNotContain("AbstractCollective")
      .Because("The abstract collective base is never dispatched and must not be registered as a consumer.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_OrphanType_HasAnyConsumerReturnsFalseAsync() {
    const string source = @"
using Whizbang.Core;

namespace MyApp;

public record OrphanEvent : IEvent { public string Id { get; init; } = string.Empty; }
";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // No handler, no perspective, no tag attribute → must not appear anywhere.
    await Assert.That(generated).DoesNotContain("OrphanEvent");
  }

  // ===== HandledMessages enumeration (topology arc phase 3) =====
  // The generated registration contributes a compile-time enumeration of every receptor's
  // message type — (MessageTypeName, ContractNamespace, MessageKind) — so the routing seam
  // (IInboxRoutingStrategy.GetSubscriptions / topology manifest) can enumerate handled
  // messages without reflection. Predicates alone cannot answer "what does this service
  // handle" — only "does it handle X".

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithCommandReceptor_EmitsHandledMessageWithCommandKindAsync() {
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp.Orders.Commands;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }
public record OrderCreated : IEvent { public string OrderId { get; init; } = string.Empty; }

public class OrderReceptor : IReceptor<CreateOrder, OrderCreated> {
  public ValueTask<OrderCreated> HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.FromResult(new OrderCreated { OrderId = message.OrderId });
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handledRegion = _extractRegion(generated!, "HandledMessages");
    await Assert.That(handledRegion).Contains("MyApp.Orders.Commands.CreateOrder")
      .Because("The receptor's message type must be enumerable for the routing seam.");
    await Assert.That(handledRegion).Contains("\"myapp.orders.commands\"")
      .Because("The contract namespace must be lowercase-invariant, matching routing-key conventions (OwnDomains, routing patterns).");
    await Assert.That(handledRegion).Contains("MessageKind.Command");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithEventReceptor_EmitsHandledMessageWithEventKindAsync() {
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp.Orders.Events;

public record OrderShipped : IEvent { public string OrderId { get; init; } = string.Empty; }

public class ShipmentReceptor : IReceptor<OrderShipped> {
  public ValueTask HandleAsync(OrderShipped message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handledRegion = _extractRegion(generated!, "HandledMessages");
    await Assert.That(handledRegion).Contains("MyApp.Orders.Events.OrderShipped");
    await Assert.That(handledRegion).Contains("\"myapp.orders.events\"");
    await Assert.That(handledRegion).Contains("MessageKind.Event");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_FrameworkSystemNamespaceReceptor_EmitsSystemKindAsync() {
    // Framework system/broadcast traffic (run-control, killswitches, durable system commands)
    // classifies as MessageKind.System even though the types implement ICommand — the
    // framework-system-namespace tier outranks interface detection, mirroring MessageKindDetector.
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace Whizbang.Core.Commands.System {
  public record FakeSystemCommand : ICommand { public string Id { get; init; } = string.Empty; }
}

namespace MyApp {
  using Whizbang.Core.Commands.System;

  public class SystemCommandReceptor : IReceptor<FakeSystemCommand> {
    public ValueTask HandleAsync(FakeSystemCommand message, CancellationToken ct = default)
      => ValueTask.CompletedTask;
  }
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handledRegion = _extractRegion(generated!, "HandledMessages");
    await Assert.That(handledRegion).Contains("Whizbang.Core.Commands.System.FakeSystemCommand");
    await Assert.That(handledRegion).Contains("MessageKind.System");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LifecycleOnlyReceptor_StillEnumeratedInHandledMessagesAsync() {
    // A [FireAt] lifecycle receptor is not an inbox handler, but its message type is still a
    // handled message — the topology seam needs the full receptor surface, not just handlers.
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace MyApp.Orders.Events;

public record OrderAudited : IEvent { public string Id { get; init; } = string.Empty; }

[FireAt(LifecycleStage.PreInboxInline)]
public class AuditReceptor : IReceptor<OrderAudited> {
  public ValueTask HandleAsync(OrderAudited message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handledRegion = _extractRegion(generated!, "HandledMessages");
    await Assert.That(handledRegion).Contains("MyApp.Orders.Events.OrderAudited");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_TwoReceptorsSameMessage_EmitsOneHandledMessageEntryAsync() {
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp.Orders.Commands;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }

public class FirstReceptor : IReceptor<CreateOrder> {
  public ValueTask HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}

public class SecondReceptor : IReceptor<CreateOrder> {
  public ValueTask HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handledRegion = _extractRegion(generated!, "HandledMessages");
    var occurrences = handledRegion.Split("MyApp.Orders.Commands.CreateOrder").Length - 1;
    await Assert.That(occurrences).IsEqualTo(1)
      .Because("Handled-message entries are deduplicated by message type name.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NoReceptors_EmitsEmptyHandledMessagesAsync() {
    const string source = @"
namespace MyApp;
public class Empty {}
";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("HandledMessages")
      .Because("The property is always emitted (empty when no receptors) so the contribution shape is uniform.");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_HandledMessagesEmission_CompilesCleanlyAsync() {
    // The emitted registration references HandledMessageInfo and MessageKind — verify the
    // generated code actually compiles against Whizbang.Core (fully-qualified names, no
    // using-collisions with consumer types).
    const string source = @"
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;

namespace MyApp.Orders.Commands;

public record CreateOrder : ICommand { public string OrderId { get; init; } = string.Empty; }

public class OrderReceptor : IReceptor<CreateOrder> {
  public ValueTask HandleAsync(CreateOrder message, CancellationToken ct = default)
    => ValueTask.CompletedTask;
}";

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(errors).IsEmpty();
  }

  // ===== Generated file structure =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AlwaysEmitsRegistryQueryClassAsync() {
    // Even with no inputs (no receptors, no perspectives, no tag attributes), the registry
    // query class is always present so consumer code can call into it without conditional refs.
    const string source = @"
namespace MyApp;
public class Empty {}
";

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    // The generator MUST always emit the registration class so that consuming assemblies
    // contribute (even an empty contribution) to the AssemblyRegistry. Without this, an
    // assembly with no receptors would skip its module-init step and miss any future
    // contribution registration symmetry.
    await Assert.That(generated).Contains("WhizbangReceptorRegistryQueryRegistration");
    await Assert.That(generated).Contains("[ModuleInitializer]");
    await Assert.That(generated).Contains("AssemblyRegistry<ReceptorRegistryContribution>.Register");
  }

  // ===== Handled collective event types (#2145) =====

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_CollectiveApplyForHandler_ListsItsEventAsAHandledCollectiveType_AndNotAMerelyDeclaredOneAsync() {
    // #2145: the store routes every collective event to the __collective__ sink, so the startup association writer and
    // the drain need the precise answer "which collective event types does a handler here apply". A collective event
    // this assembly declares but no [CollectiveApplyFor] method applies is consumed (it is kept at the receive
    // boundary) but not handled, so it is not in the list.
    const string source = """
      using Whizbang.Core.Messaging;
      using Whizbang.Core.Perspectives;

      namespace MyApp;

      public sealed class JobModel { public string Status { get; set; } = ""; }

      public sealed record ArchiveJobs(CollectiveScope Scope, System.Collections.Generic.IReadOnlyList<System.Guid> MatchedStreamIds)
        : ICollectiveEvent;

      public sealed record DeclaredOnly(CollectiveScope Scope, System.Collections.Generic.IReadOnlyList<System.Guid> MatchedStreamIds)
        : ICollectiveEvent;

      public sealed class JobPerspective {
        [CollectiveApplyFor]
        public ICollectiveSpec<JobModel> Apply(ArchiveJobs e) => null!;

        [CollectiveApplyFor]
        public ICollectiveSpec<JobModel> ApplyAgain(ArchiveJobs e) => null!;
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var handled = _extractRegion(generated!, "HandledCollectiveEventTypes");
    await Assert.That(handled).Contains("\"MyApp.ArchiveJobs, TestAssembly\"")
      .Because("the event a [CollectiveApplyFor] method applies is listed in the wire form the event store holds");
    await Assert.That(handled.Split("MyApp.ArchiveJobs").Length - 1).IsEqualTo(1)
      .Because("two handlers of one type list it once");
    await Assert.That(handled).DoesNotContain("DeclaredOnly")
      .Because("a collective event no handler here applies is consumed, not handled");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AttributedMethodThatIsNotACollectiveHandler_ListsNothingAsync() {
    // An attributed method whose shape the collective generator rejects (WHIZ116) binds nothing, so it handles nothing;
    // an ordinary attributed method is not a handler at all.
    const string source = """
      using Whizbang.Core.Messaging;
      using Whizbang.Core.Perspectives;

      namespace MyApp;

      public sealed record ArchiveJobs(CollectiveScope Scope, System.Collections.Generic.IReadOnlyList<System.Guid> MatchedStreamIds)
        : ICollectiveEvent;

      public sealed class NotAHandler {
        [CollectiveApplyFor]
        public string Apply(ArchiveJobs e) => "";

        [System.Obsolete]
        public void Other() { }
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    await Assert.That(generated).Contains("HandledCollectiveEventTypes")
      .Because("the list is always emitted, so an empty one says 'nothing here' rather than 'an older generator'");
    await Assert.That(_extractRegion(generated!, "HandledCollectiveEventTypes")).DoesNotContain("ArchiveJobs");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AttributedMethodRoslynDeclaresNoSymbolFor_ListsNothing_AndDoesNotThrowAsync() {
    // A method written directly in a namespace (CS0116) is a method declaration with no declared symbol, the bind
    // guard's one exit that a well-formed file never takes.
    const string source = """
      using Whizbang.Core.Messaging;
      using Whizbang.Core.Perspectives;

      namespace MyApp
      {
        [CollectiveApplyFor]
        ICollectiveSpec<object> Apply(object e) => null!;
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    await Assert.That(_extractRegion(generated!, "HandledCollectiveEventTypes")).DoesNotContain("object");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_HandledCollectiveEventTypesEmission_CompilesCleanlyAsync() {
    const string source = """
      using Whizbang.Core.Messaging;
      using Whizbang.Core.Perspectives;

      namespace MyApp;

      public sealed class JobModel { public string Status { get; set; } = ""; }

      public sealed record ArchiveJobs(CollectiveScope Scope, System.Collections.Generic.IReadOnlyList<System.Guid> MatchedStreamIds)
        : ICollectiveEvent;

      public sealed class JobPerspective {
        [CollectiveApplyFor]
        public ICollectiveSpec<JobModel> Apply(ArchiveJobs e) => null!;
      }
      """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<ReceptorRegistryQueryGenerator>(source);

    await Assert.That(errors).IsEmpty();
  }

  // ===== WrittenMessageTypes (#2900) =====

  private const string WRITTEN_SHAPES_SOURCE = """
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Whizbang.Core;
    using Whizbang.Core.Dispatch;

    namespace MyApp;

    public record Start : ICommand;
    public record SingleOne : IEvent;
    public record TupleFirst : IEvent;
    public record NestedDeep : IEvent;
    public record InArray : IEvent;
    public record InList : IEvent;
    public record InEnumerable : IEvent;
    public record RoutedOne : IEvent;
    public record FollowUp : ICommand;
    public record struct Maybe : IEvent;
    public record VoidOnly : IEvent;
    public abstract record AbstractEvent : IEvent;
    public interface IMarkerEvent : IEvent;
    public sealed class Outer { public record Inner : IEvent; }

    public class SingleOut : IReceptor<Start, SingleOne> {
      public ValueTask<SingleOne> HandleAsync(Start message, CancellationToken cancellationToken = default) => new(new SingleOne());
    }
    public class TupleOut : ISyncReceptor<Start, (TupleFirst, (NestedDeep, string))> {
      public (TupleFirst, (NestedDeep, string)) Handle(Start message) => default;
    }
    public class ArrayOut : ISyncReceptor<Start, InArray[]> {
      public InArray[] Handle(Start message) => [];
    }
    public class ListOut : ISyncReceptor<Start, IReadOnlyList<InList>> {
      public IReadOnlyList<InList> Handle(Start message) => [];
    }
    public class EnumerableOut : ISyncReceptor<Start, IEnumerable<InEnumerable>> {
      public IEnumerable<InEnumerable> Handle(Start message) => [];
    }
    public class RoutedOut : ISyncReceptor<Start, Routed<RoutedOne>> {
      public Routed<RoutedOne> Handle(Start message) => Route.Local(new RoutedOne());
    }
    public class CommandAndNullableOut : ISyncReceptor<Start, (FollowUp, Maybe?)> {
      public (FollowUp, Maybe?) Handle(Start message) => default;
    }
    public class NestedTypeOut : ISyncReceptor<Start, Outer.Inner> {
      public Outer.Inner Handle(Start message) => new();
    }
    public class AbstractOut : ISyncReceptor<Start, (AbstractEvent, IMarkerEvent, IEvent, int)> {
      public (AbstractEvent, IMarkerEvent, IEvent, int) Handle(Start message) => default;
    }
    public class VoidReceptor : IReceptor<VoidOnly> {
      public ValueTask HandleAsync(VoidOnly message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
    """;

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WrittenMessageTypes_UnwrapEveryCascadedShapeAsync() {
    // The written set is what the cascade writes: a receptor's response unwrapped through tuples (nested too), arrays,
    // collections, Routed<T> and nullable values, commands and events alike, in the wire form the registry compares.
    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(WRITTEN_SHAPES_SOURCE);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs");
    await Assert.That(generated).IsNotNull();
    var written = _extractRegion(generated!, "WrittenMessageTypes");
    string[] expected = [
      "MyApp.FollowUp, TestAssembly", "MyApp.InArray, TestAssembly", "MyApp.InEnumerable, TestAssembly",
      "MyApp.InList, TestAssembly", "MyApp.Maybe, TestAssembly", "MyApp.NestedDeep, TestAssembly",
      "MyApp.Outer+Inner, TestAssembly", "MyApp.RoutedOne, TestAssembly", "MyApp.SingleOne, TestAssembly",
      "MyApp.TupleFirst, TestAssembly",
    ];
    var listed = written.Split('"').Where((_, i) => i % 2 == 1).ToArray();
    await Assert.That(listed).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every cascaded message is listed once, in ordinal order, and nothing else is");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WrittenMessageTypes_LeaveOutVoidAbstractAndNonMessageResponsesAsync() {
    var result = GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(WRITTEN_SHAPES_SOURCE);

    var written = _extractRegion(GeneratorTestHelper.GetGeneratedSource(result, "WhizbangReceptorRegistryQueryRegistration.g.cs")!, "WrittenMessageTypes");
    await Assert.That(written).DoesNotContain("VoidOnly").Because("a void receptor returns nothing to cascade");
    await Assert.That(written).DoesNotContain("Start").Because("the message a receptor handles is consumed, not written");
    await Assert.That(written).DoesNotContain("AbstractEvent").Because("an abstract type names no concrete message");
    await Assert.That(written).DoesNotContain("IMarkerEvent");
    await Assert.That(written).DoesNotContain("System.").Because("a value that is not a message is not written");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NoResponseReceptor_EmitsAnEmptyWrittenListAsync() {
    // Always emitted, so an empty list says "writes nothing here" and only an older generator's contribution reads as unknown.
    const string source = """
      using System.Threading;
      using System.Threading.Tasks;
      using Whizbang.Core;

      namespace MyApp;

      public record Ping : IEvent;
      public class PingReceptor : IReceptor<Ping> {
        public ValueTask HandleAsync(Ping message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
      }
      """;

    var generated = GeneratorTestHelper.GetGeneratedSource(
      GeneratorTestHelper.RunGenerator<ReceptorRegistryQueryGenerator>(source), "WhizbangReceptorRegistryQueryRegistration.g.cs");

    await Assert.That(generated).Contains("WrittenMessageTypes = new string[] {");
    await Assert.That(_extractRegion(generated!, "WrittenMessageTypes")).DoesNotContain("\"");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WrittenMessageTypesEmission_CompilesCleanlyAsync() {
    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<ReceptorRegistryQueryGenerator>(WRITTEN_SHAPES_SOURCE);

    await Assert.That(errors).IsEmpty();
  }

  // ===== Helpers =====

  /// <summary>
  /// Extracts the body of a named property initializer for content assertions.
  /// Looks for "AnyConsumerTypes" / "InboxHandlerTypes" / etc.
  /// </summary>
  private static string _extractRegion(string source, string fieldName) {
    var fieldStart = source.IndexOf(fieldName, StringComparison.Ordinal);
    if (fieldStart < 0) {
      return string.Empty;
    }
    var braceStart = source.IndexOf('{', fieldStart);
    if (braceStart < 0) {
      return string.Empty;
    }
    var depth = 0;
    for (var i = braceStart; i < source.Length; i++) {
      if (source[i] == '{') {
        depth++;
      } else if (source[i] == '}') {
        depth--;
        if (depth == 0) {
          return source[braceStart..(i + 1)];
        }
      }
    }
    return source[braceStart..];
  }

  /// <summary>
  /// Extracts the array literal between <c>stageTypes[LifecycleStage.&lt;name&gt;]</c> and
  /// the next <c>}</c>. The generator emits per-stage entries like:
  /// <c>stageTypes[LifecycleStage.PreInboxInline] = new string[] { "...", };</c>
  /// </summary>
  private static string _extractStageArrayLiteral(string source, string stageName) {
    var marker = $"LifecycleStage.{stageName}";
    var idx = source.IndexOf(marker, StringComparison.Ordinal);
    if (idx < 0) {
      return string.Empty;
    }
    var braceStart = source.IndexOf('{', idx);
    if (braceStart < 0) {
      return string.Empty;
    }
    var braceEnd = source.IndexOf('}', braceStart);
    if (braceEnd < 0) {
      return source[braceStart..];
    }
    return source[braceStart..(braceEnd + 1)];
  }
}
