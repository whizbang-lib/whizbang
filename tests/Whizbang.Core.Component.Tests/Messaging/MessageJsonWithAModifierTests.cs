// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>A message in a list of them.</summary>
public sealed record BuyerListed([property: StreamId] Guid Id, string Buyer) : IEvent;

/// <summary>
/// A host may add a rule of its own to message JSON. Each type a message list can hold is configured once on settings made for
/// the trial, which System.Text.Json must not take for the originals: it shares what it knows between equal settings, and the
/// trial then waited for the very setup that was waiting for it, for good. They were told apart by wrapping the resolver once
/// more, which wraps nothing when there is only one, as there is with a rule added.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Serialization/JsonContextRegistry.cs</code-under-test>
[Category("JsonSerialization")]
public class MessageJsonWithAModifierTests {
  [Test]
  [Timeout(60_000)]
  public async Task AListOfMessages_IsWritten_WithARuleAddedToTheJsonAsync(CancellationToken cancellationToken) {
    var options = new JsonSerializerOptions(JsonContextRegistry.CreateCombinedOptions());
    options.TypeInfoResolver = options.TypeInfoResolver!.WithAddedModifier(static _ => { });
    List<IMessage> messages = [new BuyerListed(Guid.CreateVersion7(), "Ann")];

    var written = await Task.Run(() => JsonSerializer.Serialize(messages, options.GetTypeInfo(typeof(List<IMessage>))), cancellationToken).WaitAsync(cancellationToken);

    await Assert.That(written).Contains("\"$type\"").And.Contains("\"Ann\"");
  }
}
