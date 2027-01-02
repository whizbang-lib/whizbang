// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

// Contract namespaces for the phase-6 publisher-flip E2E locks (RabbitMQ tier). The CLR
// namespace IS the routing input: each maps to a topic exchange the handling service
// declares at subscribe time (dark provisioning) —
// WbTopo.Orders.Commands  → inbox.wbtopo.orders.commands  (single handler)
// WbTopo.Billing.Commands → inbox.wbtopo.billing.commands (multi handler)
// WbTopo.Fifo.Commands    → inbox.wbtopo.fifo.commands    (ordering pair, namespace A)
// WbTopo.Fifo2.Commands   → inbox.wbtopo.fifo2.commands   (ordering pair, namespace B)
namespace WbTopo.Orders.Commands {
  /// <summary>Single-handler flip command.</summary>
  public sealed record PlaceOrder(string Marker);
}

namespace WbTopo.Billing.Commands {
  /// <summary>Multi-handler flip command.</summary>
  public sealed record ChargeCard(string Marker);
}

namespace WbTopo.Fifo.Commands {
  /// <summary>Ordering-lock command, namespace A of the cross-namespace interleave pair.</summary>
  public sealed record FifoStep(string Marker, int Sequence);
}

namespace WbTopo.Fifo2.Commands {
  /// <summary>Ordering-lock command, namespace B of the cross-namespace interleave pair.</summary>
  public sealed record Fifo2Step(string Marker, int Sequence);
}

namespace WbTopo.Renamed.Commands {
  /// <summary>A command a rename moved here (<see cref="Whizbang.Transports.RabbitMQ.Integration.Tests.RenamedMessageNames"/>).</summary>
  public sealed record PlaceRenamedOrder(string Marker) : Whizbang.Core.ICommand;
}

namespace WbTopo.Renamed.Events {
  /// <summary>An event a rename moved here (<see cref="Whizbang.Transports.RabbitMQ.Integration.Tests.RenamedMessageNames"/>).</summary>
  public sealed record RenamedOrderPlaced([property: Whizbang.Core.StreamId] Guid OrderId, string Marker) : Whizbang.Core.IEvent;
}

namespace Whizbang.Transports.RabbitMQ.Integration.Tests {
  /// <summary>The names the renamed messages had, which a sender not yet released since still sends.</summary>
  internal static class RenamedMessageNames {
    internal const string COMMAND = "WbTopoLegacy.Sales.Commands.SubmitOrder";
    internal const string EVENT = "WbTopoLegacy.Sales.Events.OrderSubmitted";

    /// <summary>The wire form of a former name, in the contracts' own assembly.</summary>
    internal static string Wire(string formerName) =>
      TypeNameFormatter.FormatFormerName(typeof(WbTopo.Renamed.Commands.PlaceRenamedOrder), formerName);

    /// <summary>The envelope's wire form around a former name.</summary>
    internal static string Envelope(string formerName) =>
      $"Whizbang.Core.Observability.MessageEnvelope`1[[{Wire(formerName)}]], Whizbang.Core";
  }

  /// <summary>
  /// Source-generated JSON context for the phase-6 flip-lock command types, registered
  /// alongside <see cref="TestJsonContext"/> via JsonContextRegistry.
  /// </summary>
  [JsonSerializable(typeof(WbTopo.Orders.Commands.PlaceOrder))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Orders.Commands.PlaceOrder>))]
  [JsonSerializable(typeof(WbTopo.Billing.Commands.ChargeCard))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Billing.Commands.ChargeCard>))]
  [JsonSerializable(typeof(WbTopo.Fifo.Commands.FifoStep))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Fifo.Commands.FifoStep>))]
  [JsonSerializable(typeof(WbTopo.Fifo2.Commands.Fifo2Step))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Fifo2.Commands.Fifo2Step>))]
  [JsonSerializable(typeof(WbTopo.Renamed.Commands.PlaceRenamedOrder))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Renamed.Commands.PlaceRenamedOrder>))]
  [JsonSerializable(typeof(WbTopo.Renamed.Events.RenamedOrderPlaced))]
  [JsonSerializable(typeof(MessageEnvelope<WbTopo.Renamed.Events.RenamedOrderPlaced>))]
  [JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
  )]
  public partial class WbTopoJsonContext : JsonSerializerContext;

  /// <summary>Registers the flip-lock command types with JsonContextRegistry before Main().</summary>
  internal static class WbTopoJsonContextRegistration {
    [ModuleInitializer]
    internal static void Register() {
      JsonContextRegistry.RegisterContext(WbTopoJsonContext.Default);
      _registerEnvelope<WbTopo.Orders.Commands.PlaceOrder>();
      _registerEnvelope<WbTopo.Billing.Commands.ChargeCard>();
      _registerEnvelope<WbTopo.Fifo.Commands.FifoStep>();
      _registerEnvelope<WbTopo.Fifo2.Commands.Fifo2Step>();
      _registerEnvelope<WbTopo.Renamed.Commands.PlaceRenamedOrder>();
      _registerEnvelope<WbTopo.Renamed.Events.RenamedOrderPlaced>();
      _registerFormerName<WbTopo.Renamed.Commands.PlaceRenamedOrder>(RenamedMessageNames.COMMAND);
      _registerFormerName<WbTopo.Renamed.Events.RenamedOrderPlaced>(RenamedMessageNames.EVENT);
    }

    // The aliases the generator emits for a ledger's former name.
    private static void _registerFormerName<TPayload>(string formerName) {
      JsonContextRegistry.RegisterTypeName(RenamedMessageNames.Wire(formerName), typeof(TPayload), WbTopoJsonContext.Default);
      JsonContextRegistry.RegisterTypeName(
        RenamedMessageNames.Envelope(formerName), typeof(MessageEnvelope<TPayload>), WbTopoJsonContext.Default);
    }

    private static void _registerEnvelope<TPayload>() {
      JsonContextRegistry.RegisterTypeName(
        typeof(MessageEnvelope<TPayload>).AssemblyQualifiedName!,
        typeof(MessageEnvelope<TPayload>),
        WbTopoJsonContext.Default);
      JsonContextRegistry.RegisterTypeName(
        typeof(TPayload).AssemblyQualifiedName!,
        typeof(TPayload),
        WbTopoJsonContext.Default);
    }
  }
}
