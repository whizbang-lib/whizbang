// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Workers;
using Whizbang.NativeAot.Integration.Tests.Generated;

namespace Whizbang.NativeAot.Integration.Tests.Dispatch;

/// <summary>An enum a tagged message carries.</summary>
public enum NativeShade {
  /// <summary>Pale.</summary>
  Pale = 1,
  /// <summary>Deep.</summary>
  Deep = 7,
}

/// <summary>A strong id a tagged message carries, top level and nested.</summary>
[WhizbangId]
public readonly partial struct NativeCustomerId;

/// <summary>A nested value a tagged message carries.</summary>
public sealed record NativeAddress(string Street, string City, NativeCustomerId Owner);

/// <summary>
/// A tagged command carrying one property of each value shape a tag payload writes: the shapes whose payload builder
/// serialized an object bag by reflection and failed under native AOT (#3101).
/// </summary>
[SignalTag(Tag = "native-shapes", ExtraJson = """{"source":"native"}""")]
public sealed record NativeShapesCommand(
  Guid Id,
  string Name,
  decimal Amount,
  NativeShade Shade,
  NativeCustomerId Customer,
  NativeAddress Address,
  IReadOnlyList<string> Labels) : ICommand;

/// <summary>Handles <see cref="NativeShapesCommand"/> and records that it ran.</summary>
public sealed class NativeShapesReceptor : IReceptor<NativeShapesCommand> {
  /// <summary>Completed with the command once a receptor has handled it.</summary>
  internal static TaskCompletionSource<NativeShapesCommand> Handled { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public ValueTask HandleAsync(NativeShapesCommand message, CancellationToken cancellationToken = default) {
    Handled.TrySetResult(message);
    return ValueTask.CompletedTask;
  }
}

/// <summary>
/// The same shapes with no <c>ExtraJson</c>: its payload comes from the extracted properties alone, the half of #3101
/// that serialized an object bag by reflection (the other half was <c>ExtraJson</c> with quotes).
/// </summary>
[SignalTag(Tag = "native-bare-shapes")]
public sealed record NativeBareShapesCommand(
  Guid Id,
  decimal Amount,
  NativeShade Shade,
  NativeCustomerId Customer,
  NativeAddress Address) : ICommand;

/// <summary>Handles <see cref="NativeBareShapesCommand"/>.</summary>
public sealed class NativeBareShapesReceptor : IReceptor<NativeBareShapesCommand> {
  public ValueTask HandleAsync(NativeBareShapesCommand message, CancellationToken cancellationToken = default) =>
    ValueTask.CompletedTask;
}

/// <summary>Captures the payload of each signal tag, by tag.</summary>
public sealed class CapturingSignalHook : IMessageTagHook<SignalTagAttribute> {
  private static readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _payloads = new(StringComparer.Ordinal);

  /// <summary>Completed with the raw text of the first payload written for <paramref name="tag"/>.</summary>
  internal static Task<string> PayloadOf(string tag) => _slot(tag).Task;

  public ValueTask<JsonElement?> OnTaggedMessageAsync(TagContext<SignalTagAttribute> context, CancellationToken ct) {
    _slot(context.Attribute.Tag).TrySetResult(context.Payload.GetRawText());
    return ValueTask.FromResult<JsonElement?>(null);
  }

  private static TaskCompletionSource<string> _slot(string tag) =>
    _payloads.GetOrAdd(tag, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>
/// Dispatch, a receptor and a tag hook, end to end under native AOT (#3121): the generated dispatcher routes the command,
/// and the generated tag payload builder writes every value shape without reflection (#3101).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Tags/TagPayloadWriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/MessageTagDiscoveryGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/ReceptorDiscoveryGenerator.cs</code-under-test>
[NotInParallel(nameof(TaggedDispatchTests))]
public class TaggedDispatchTests {
  [Test]
  public async Task LocalInvoke_TaggedCommand_RunsTheReceptorAndWritesTheTagPayloadAsync(CancellationToken cancellationToken) {
    NativeShapesReceptor.Handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var provider = _buildProvider();
    var customer = NativeCustomerId.From(Guid.Parse("01938a5e-0000-7000-8000-000000000001"));
    var command = new NativeShapesCommand(
      Guid.Parse("01938a5e-0000-7000-8000-000000000002"),
      "a \"quoted\" name",
      12.50m,
      NativeShade.Deep,
      customer,
      new NativeAddress("1 Main St", "Springfield", customer),
      ["first", "second"]);

    await provider.GetRequiredService<IDispatcher>().LocalInvokeAsync((object)command);

    var handled = await NativeShapesReceptor.Handled.Task.WaitAsync(cancellationToken);
    var payload = await CapturingSignalHook.PayloadOf("native-shapes").WaitAsync(cancellationToken);
    await Assert.That(handled).IsEqualTo(command);
    const string EXPECTED =
      """{"Id":"01938a5e-0000-7000-8000-000000000002","Name":"a \u0022quoted\u0022 name","Amount":12.50,"Shade":7,"Customer":"01938a5e-0000-7000-8000-000000000001","Address":{"Street":"1 Main St","City":"Springfield","Owner":"01938a5e-0000-7000-8000-000000000001"},"Labels":["first","second"],"source":"native"}""";
    await Assert.That(payload).IsEqualTo(EXPECTED);
  }

  [Test]
  public async Task LocalInvoke_TaggedCommandWithoutExtraJson_WritesThePropertiesWithoutReflectionAsync(CancellationToken cancellationToken) {
    await using var provider = _buildProvider();
    var customer = NativeCustomerId.From(Guid.Parse("01938a5e-0000-7000-8000-000000000003"));
    var command = new NativeBareShapesCommand(
      Guid.Parse("01938a5e-0000-7000-8000-000000000004"),
      0.5m,
      NativeShade.Pale,
      customer,
      new NativeAddress("2 Side St", "Shelbyville", customer));

    await provider.GetRequiredService<IDispatcher>().LocalInvokeAsync((object)command);

    var payload = await CapturingSignalHook.PayloadOf("native-bare-shapes").WaitAsync(cancellationToken);
    const string EXPECTED =
      """{"Id":"01938a5e-0000-7000-8000-000000000004","Amount":0.5,"Shade":1,"Customer":"01938a5e-0000-7000-8000-000000000003","Address":{"Street":"2 Side St","City":"Shelbyville","Owner":"01938a5e-0000-7000-8000-000000000003"}}""";
    await Assert.That(payload).IsEqualTo(EXPECTED);
  }

  private static ServiceProvider _buildProvider() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangMessageSecurity(options => {
      options.ExemptMessageTypes.Add(typeof(NativeShapesCommand));
      options.ExemptMessageTypes.Add(typeof(NativeBareShapesCommand));
    });
    services.AddWhizbang(options => options.Tags.UseHook<SignalTagAttribute, CapturingSignalHook>());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var provider = services.BuildServiceProvider();
    provider.GetService<ISchemaReadyGate>()?.MarkReady();
    return provider;
  }
}
