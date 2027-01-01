// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Transports;

/// <summary>A state a message carries, declared here so this assembly's generated context describes it.</summary>
public enum WireFormatShipmentState {
  /// <summary>Waiting.</summary>
  Pending = 1,
  /// <summary>On its way.</summary>
  Shipped = 7,
}

/// <summary>A message with an enum and a nullable enum, as a consumer declares one.</summary>
public sealed record WireFormatShipmentStateChanged(
  Guid ShipmentId,
  WireFormatShipmentState State,
  WireFormatShipmentState? Previous) : ICommand;

/// <summary>
/// What <see cref="JsonMessageSerializer"/> writes through the registered options is its wire format: a peer on the
/// previous version reads it during a rolling deploy. Its string enums moved from the non-generic
/// <see cref="JsonStringEnumConverter"/>, which native AOT cannot guarantee, to one closed converter per enum (#3137),
/// and these tests hold the bytes and every enum's form to what the non-generic converter wrote.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Transports/JsonMessageSerializer.cs</code-under-test>
[Category("Core")]
[Category("Transports")]
public class JsonMessageSerializerWireFormatTests {
  // Captured from JsonMessageSerializer at 109e92bbd, when it added the non-generic JsonStringEnumConverter: the
  // dispatch context's enums as names, the message's own enums and the hop type as numbers.
  private const string GOLDEN =
    """
    {"id":"01938a5e-0000-7000-8000-000000000101","p":{"ShipmentId":"01938a5e-0000-7000-8000-000000000102","State":7,"Previous":1},"h":[{"si":{"sn":"orders","ii":"01938a5e-0000-7000-8000-000000000103","hn":"host-1","pi":42},"ts":"2026-12-15T12:00:00+00:00","to":"orders","st":"01938a5e-0000-7000-8000-000000000102"},{"ty":1,"si":{"sn":"billing","ii":"01938a5e-0000-7000-8000-000000000104","hn":"host-2","pi":7},"ts":"2026-12-15T11:59:00+00:00"}],"sto":false,"pri":250,"v":1,"dc":{"m":"Outbox","s":"Outbox","d":false},"sid":"00000000-0000-0000-0000-000000000000","sseq":0}
    """;

  [Test]
  public async Task SerializeAsync_AnEnvelopeThroughTheRegisteredOptions_IsByteIdenticalToThePreviousVersionAsync() {
    var serializer = new JsonMessageSerializer(JsonContextRegistry.CreateCombinedOptions());

    var json = Encoding.UTF8.GetString(await serializer.SerializeAsync(_goldenEnvelope()));

    await Assert.That(json).IsEqualTo(GOLDEN);
  }

  [Test]
  public async Task DeserializeAsync_ThePreviousVersionsBytes_ReadBackAsync() {
    var serializer = new JsonMessageSerializer(JsonContextRegistry.CreateCombinedOptions());

    var back = (MessageEnvelope<WireFormatShipmentStateChanged>)await serializer.DeserializeAsync<WireFormatShipmentStateChanged>(
      Encoding.UTF8.GetBytes(GOLDEN));

    await Assert.That(back.Payload).IsEqualTo(_goldenEnvelope().Payload);
    await Assert.That(back.DispatchContext.Mode).IsEqualTo(DispatchModes.Outbox);
    await Assert.That(back.DispatchContext.Source).IsEqualTo(MessageSource.Outbox);
  }

  // Every enum the envelope's own types reach is written the way the non-generic converter wrote it: by name where the
  // options' converters reach its metadata, as a number where they do not. An enum added to the envelope whose metadata
  // the converters reach, with no closed converter of its own, fails here, naming it.
  [Test]
  public async Task EveryEnumTheEnvelopeReaches_IsWrittenAsThePreviousVersionWroteItAsync() {
    var current = JsonContextRegistry.CreateCombinedOptions();
    _ = new JsonMessageSerializer(current);
    var previous = JsonContextRegistry.CreateCombinedOptions();
#pragma warning disable IL3050 // the previous version's converter, the reference the current one is held to (JIT only)
    previous.Converters.Add(new JsonStringEnumConverter());
#pragma warning restore IL3050

    var enums = _enumsReachedBy(typeof(MessageEnvelope<WireFormatShipmentStateChanged>));
    var differing = enums
      .Where(e => _writeEveryValue(e, current) != _writeEveryValue(e, previous))
      .Select(e => e.FullName)
      .ToList();

    await Assert.That(enums).Contains(typeof(DispatchModes))
      .Because("the walk reaches the dispatch context, or it proves nothing");
    await Assert.That(enums).Contains(typeof(MessageSource));
    await Assert.That(differing).IsEmpty()
      .Because("each of these needs a closed JsonStringEnumConverter<TEnum> in JsonMessageSerializer");
  }

  // An enum no registered context describes on its own (the hop type, written by the hop's converter) is out of reach
  // of the options' converters under either version, so it reads the same under both.
  private static string _writeEveryValue(Type enumType, JsonSerializerOptions options) {
    JsonTypeInfo info;
    try {
      info = options.GetTypeInfo(enumType);
    } catch (NotSupportedException) {
      return "no metadata of its own";
    }
    return string.Join(",", Enum.GetValuesAsUnderlyingType(enumType).Cast<object>()
      .Select(value => JsonSerializer.Serialize(Enum.ToObject(enumType, value), info)));
  }

  // Every enum reachable from the envelope type through public instance properties, generic arguments, array elements
  // and nullable wrappers. Reflection is fine here: this is a JIT test of what the serializer's options describe.
  private static HashSet<Type> _enumsReachedBy(Type root) {
    var enums = new HashSet<Type>();
    var seen = new HashSet<Type>();
    var pending = new Stack<Type>([root]);
    while (pending.Count > 0) {
      var type = pending.Pop();
      if (!seen.Add(type)) {
        continue;
      }
      if (type.IsEnum) {
        enums.Add(type);
        continue;
      }
      if (type.IsArray) {
        pending.Push(type.GetElementType()!);
        continue;
      }
      foreach (var argument in type.IsGenericType ? type.GetGenericArguments() : []) {
        pending.Push(argument);
      }
      if (type.Namespace?.StartsWith("Whizbang", StringComparison.Ordinal) != true) {
        continue;
      }
      foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)) {
        pending.Push(property.PropertyType);
      }
    }
    return enums;
  }

  private static MessageEnvelope<WireFormatShipmentStateChanged> _goldenEnvelope() => new() {
    MessageId = MessageId.From(Guid.Parse("01938a5e-0000-7000-8000-000000000101")),
    Payload = new WireFormatShipmentStateChanged(
      Guid.Parse("01938a5e-0000-7000-8000-000000000102"), WireFormatShipmentState.Shipped, WireFormatShipmentState.Pending),
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        ServiceInstance = new ServiceInstanceInfo {
          ServiceName = "orders", InstanceId = Guid.Parse("01938a5e-0000-7000-8000-000000000103"), HostName = "host-1", ProcessId = 42,
        },
        Timestamp = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
        Topic = "orders",
        StreamId = "01938a5e-0000-7000-8000-000000000102",
      },
      new MessageHop {
        Type = HopType.Causation,
        ServiceInstance = new ServiceInstanceInfo {
          ServiceName = "billing", InstanceId = Guid.Parse("01938a5e-0000-7000-8000-000000000104"), HostName = "host-2", ProcessId = 7,
        },
        Timestamp = new DateTimeOffset(2026, 12, 15, 11, 59, 0, TimeSpan.Zero),
      },
    ],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Priority = 250,
  };
}
