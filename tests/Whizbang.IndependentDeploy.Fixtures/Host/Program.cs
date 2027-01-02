// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.IndependentDeploy.Contracts;
using Whizbang.IndependentDeploy.Host;
using Whizbang.IndependentDeploy.Host.Generated;
using Whizbang.Testing.MultiService;

// One service process, built against one build of the contracts assembly.
//   send <dir>            writes each message as the bytes and envelope type name a broker would carry
//   receive <dir> <out>   receives every message in <dir> through the real receive worker and runs its receptors
var id = Guid.Parse("01900000-0000-7000-8000-000000000001");
switch (args) {
  case ["send", var dir]:
    Directory.CreateDirectory(dir);
    foreach (var message in _messages(id)) {
      _send(dir, message);
    }
    return 0;
  case ["receive", var dir, var output]:
    await File.WriteAllTextAsync(output, (await _receiveAsync(dir)).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    return 0;
  default:
    await Console.Error.WriteLineAsync("usage: send <dir> | receive <dir> <out>");
    return 2;
}

static IEnumerable<object> _messages(Guid id) => [
  new Unchanged(id, "Ada"),
#if LATER
  new OptionalFieldAdded { OrderId = id, Note = "later" },
  new RequiredFieldAdded { OrderId = id, Region = "north" },
  new RequiredFieldRemoved { OrderId = id },
  new FieldRenamed { OrderId = id, BuyerName = "Ada" },
  new FieldTypeChanged { OrderId = id, Quantity = 12, QuantityText = "12" },
  new FieldWidened { OrderId = id, Amount = 2, ExactAmount = 1.5m },
  new EnumMemberAdded { OrderId = id, Status = OrderStatus.Held },
  new NestedFieldRenamed { OrderId = id, ShipTo = new Address { Street = "Main", Unit = "4B" } },
  new DerivedTypeAdded { OrderId = id, Payment = new TransferPayment { Reference = "T1" } },
  new CommandOptionalFieldAdded { OrderId = id, Note = "later" },
  new MessageAdded { OrderId = id },
  new MessageAfterRename { OrderId = id },
#else
  new OptionalFieldAdded { OrderId = id },
  new RequiredFieldAdded { OrderId = id },
  new RequiredFieldRemoved { OrderId = id, LegacyCode = "L1" },
  new FieldRenamed { OrderId = id, CustomerName = "Ada" },
  new FieldTypeChanged { OrderId = id, Quantity = 12 },
  new FieldWidened { OrderId = id, Amount = 2 },
  new EnumMemberAdded { OrderId = id, Status = OrderStatus.Placed },
  new NestedFieldRenamed { OrderId = id, ShipTo = new Address { Street = "Main", Suite = "4B" } },
  new DerivedTypeAdded { OrderId = id, Payment = new CardPayment { LastFour = "4242" } },
  new CommandOptionalFieldAdded { OrderId = id },
  new MessageBeforeRename { OrderId = id },
#endif
];

static void _send(string dir, object message) {
  var options = JsonContextRegistry.CreateCombinedOptions();
  // Written by what every sender writes with, which says the version and the names a field had.
  var envelope = new EnvelopeSerializer(options).SerializeEnvelope(new MessageEnvelope<object> {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = message,
    Hops = [new MessageHop { Type = HopType.Current, Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), ServiceInstance = ServiceInstanceInfo.Unknown }],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
  }).JsonEnvelope;
  var name = message.GetType().Name;
  File.WriteAllBytes(Path.Combine(dir, name + ".json"), JsonSerializer.SerializeToUtf8Bytes(envelope, options.GetTypeInfo(envelope.GetType())));
#pragma warning disable RS0030 // versioned on purpose: the envelope type name a sender puts on the wire, as EnvelopeSerializer writes it
  File.WriteAllText(Path.Combine(dir, name + ".type"), EnvelopeTypeNameHelper.Format(TypeNameFormatter.AssemblyQualifiedName(message.GetType())));
#pragma warning restore RS0030
}

static async Task<JsonArray> _receiveAsync(string dir) {
  var options = JsonContextRegistry.CreateCombinedOptions();
  var broker = new BrokerReadTransport(options);
  await using var harness = await MultiServiceHarness.Create()
    .AddService("receiver", service => service.Configure(services => {
      // The harness answers yes for every message; this process asks its own generated registry, as a real host does.
      services.RemoveAll<IReceptorRegistryQuery>();
      services.RemoveAll<ITransport>();
      services.AddSingleton<ITransport>(broker);
      services.AddReceptors();
      services.AddSingleton(new Whizbang.Core.Security.MessageSecurityOptions { AllowAnonymous = true });   // the messages carry no scope
      services.AddWhizbangDispatcher();
      services.AddWhizbangLifecycleMessageDeserializer();
    }))
    .StartAsync();
  var receiver = harness.GetService("receiver");
  var results = new JsonArray();
  string[] files = [.. Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal)];
  for (var i = 0; i < files.Length; i++) {
    JsonNode result = await _receiveOneAsync(broker, receiver, files[i], options, i + 1);
    results.Add(result);
  }
  return results;
}

static async Task<JsonObject> _receiveOneAsync(
    BrokerReadTransport broker, MultiServiceHarness.ServiceRuntime receiver, string file, JsonSerializerOptions options, int count) {
  var bytes = await File.ReadAllBytesAsync(file);
  var envelope = (MessageEnvelope<JsonElement>)JsonSerializer.Deserialize(bytes, options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
  var result = new JsonObject {
    ["message"] = Path.GetFileNameWithoutExtension(file),
    ["sent"] = JsonNode.Parse(envelope.Payload.GetRawText()),
  };
  await broker.DeliverAsync(bytes, await File.ReadAllTextAsync(Path.ChangeExtension(file, ".type")));
  // Returns as soon as the row is there; the minute only bounds a run in which it never comes.
  var row = (await receiver.Inbox.WaitForInboxAsync(count, TimeSpan.FromMinutes(1)))[^1];
  result["storedType"] = row.MessageType;
  result["storedPayload"] = JsonNode.Parse(row.Envelope.Payload.GetRawText());
  result["discarded"] = row.DiscardedOnReceive;
  if (row.DiscardedOnReceive is not null) {
    return result;
  }
  // What the inbox dispatch worker does with a claimed row: read it by its stored name, then run its receptors.
  Handled.Clear();
  await using var scope = receiver.Provider.CreateAsyncScope();
  object payload;
  try {
    payload = receiver.Provider.GetRequiredService<ILifecycleMessageDeserializer>().DeserializeFromJsonElement(row.Envelope.Payload, row.MessageType);
  } catch (InvalidOperationException refusal) {
    result["refused"] = refusal.Message;
    // Held until a build that has the version starts, rather than for an operator.
    result["waits"] = MessageContracts.Registered.IsLaterThanThisBuilds(row.MessageType, row.Envelope.Contract);
    return result;
  }
  var typed = row.Envelope.ReconstructWithPayload(payload);
  await scope.ServiceProvider.GetRequiredService<IReceptorInvoker>().InvokeAsync(typed, LifecycleStage.PostInboxDetached);
  result["handled"] = Handled.Last is { } seen
    ? JsonNode.Parse(JsonSerializer.Serialize(seen, options.GetTypeInfo(seen.GetType())))
    : null;
  return result;
}
