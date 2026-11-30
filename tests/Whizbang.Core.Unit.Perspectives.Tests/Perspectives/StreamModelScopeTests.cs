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
using Whizbang.Core.Security;
using Whizbang.Core.Tests.Perspectives.RunnerBase;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The stream model's scope (#2674): <see cref="IStreamModel{TModel}.GetAsync"/> applies the caller's scope, as a lens's
/// default scope does, and <see cref="IStreamModel{TModel}.GetUnscopedAsync"/> is the explicit read across scopes. The
/// scope is built here and handed to the fold, which judges the model's row against it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PendingStreamEvents.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
public class StreamModelScopeTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task GetAsync_HandsTheFoldTheCallersTenant_WhenNothingIsConfiguredAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: "tenant-a", defaultScope: null));

    _ = await streamModel.GetAsync(_stream);

    var scope = fold.Options[0].Scope;
    await Assert.That(scope.HasValue).IsTrue()
      .Because("the safe read is the one a caller gets without configuring anything: Tenant, as the lens's default");
    await Assert.That(scope!.Value.Filters).IsEqualTo(ScopeFilters.Tenant);
    await Assert.That(scope.Value.TenantId).IsEqualTo("tenant-a");
  }

  [Test]
  public async Task GetAsync_HandsTheFoldTheConfiguredDefaultScope_AsTheLensBuildsItAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: "tenant-a", defaultScope: QueryScope.User, user: "user-1"));

    _ = await streamModel.GetAsync(_stream);

    var scope = fold.Options[0].Scope!.Value;
    await Assert.That(scope.Filters).IsEqualTo(ScopeFilters.Tenant | ScopeFilters.User);
    await Assert.That(scope.TenantId).IsEqualTo("tenant-a");
    await Assert.That(scope.UserId).IsEqualTo("user-1");
  }

  [Test]
  public async Task GetAsync_UnderAGlobalDefaultScope_ReadsAcrossScopes_WithNoContextNeededAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: null, defaultScope: QueryScope.Global, withContext: false));

    _ = await streamModel.GetAsync(_stream);

    await Assert.That(fold.Options[0].Scope).IsNull();
  }

  [Test]
  public async Task GetAsync_WithNoScopeContext_RefusesBeforeReading_AndNamesTheUnscopedReadAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: null, defaultScope: null, withContext: false));

    var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await streamModel.GetAsync(_stream));

    await Assert.That(refused!.Message).Contains("GetUnscopedAsync");
    await Assert.That(refused.Message).Contains("Tenant");
    await Assert.That(fold.Options).IsEmpty().Because("nothing is read for a caller whose scope is unknown");
  }

  [Test]
  public async Task GetAsync_WithNoScopeAccessorRegistered_RefusesAsTheLensDoesAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, new ServiceCollection().BuildServiceProvider());

    await Assert.ThrowsAsync<InvalidOperationException>(async () => await streamModel.GetAsync(_stream));
  }

  [Test]
  public async Task GetAsync_WithAContextMissingTheTenant_RefusesAsTheLensDoesAsync() {
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: null, defaultScope: null));

    var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await streamModel.GetAsync(_stream));

    await Assert.That(refused!.Message).Contains("TenantId");
  }

  [Test]
  public async Task GetAsync_ReturnsWhatTheFoldAnswersAsync() {
    var model = new RbModel { Id = _stream, Marks = "folded" };
    var streamModel = new StreamModel<RbModel>(new OptionsFold { Result = model }, _services(tenant: "tenant-a", defaultScope: null));

    await Assert.That(await streamModel.GetAsync(_stream)).IsSameReferenceAs(model);
  }

  [Test]
  public async Task GetUnscopedAsync_HandsTheFoldNoScope_WhateverTheCallersScopeAsync() {
    var model = new RbModel { Id = _stream, Marks = "folded" };
    var fold = new OptionsFold { Result = model };
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: null, defaultScope: null, withContext: false));

    var read = await streamModel.GetUnscopedAsync(_stream);

    await Assert.That(read).IsSameReferenceAs(model);
    await Assert.That(fold.Options[0]).IsSameReferenceAs(StreamFoldOptions.Unscoped);
    await Assert.That(fold.StreamIds).IsEquivalentTo([_stream]);
  }

  [Test]
  public async Task GetAsync_HandsEachPendingEventTheScopeItWasEmittedUnderAsync() {
    var payload = new RbMarked { StreamId = _stream, Mark = "p" };
    var deserializer = new KeyedDeserializer();
    var fold = new OptionsFold();
    var streamModel = new StreamModel<RbModel>(fold, _services(tenant: "tenant-a", defaultScope: null, deserializer: deserializer));
    var message = _event(payload, deserializer) with { Scope = new PerspectiveScope { TenantId = "tenant-b" } };

    using (var collecting = DispatchOutboxCollector.BeginCollecting()) {
      collecting.Collector.Add(message);
      _ = await streamModel.GetAsync(_stream);
    }

    await Assert.That(fold.Pending[0]).Count().IsEqualTo(1);
    await Assert.That(fold.Pending[0][0].Scope!.TenantId).IsEqualTo("tenant-b");
  }

  private static ServiceProvider _services(
      string? tenant, QueryScope? defaultScope, string? user = null, bool withContext = true, KeyedDeserializer? deserializer = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IScopeContextAccessor>(new FixedScopeAccessor {
      Current = withContext
        ? new ScopeContext {
          Scope = new PerspectiveScope { TenantId = tenant, UserId = user },
          Roles = new HashSet<string>(),
          Permissions = new HashSet<Permission>(),
          SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
          Claims = new Dictionary<string, string>(),
        }
        : null,
    });
    if (defaultScope is { } configured) {
      services.AddSingleton(Options.Create(new WhizbangCoreOptions { DefaultQueryScope = configured }));
    }
    if (deserializer is not null) {
      services.AddSingleton<ILifecycleMessageDeserializer>(deserializer);
    }
    return services.BuildServiceProvider();
  }

  private static OutboxMessage _event(IEvent payload, KeyedDeserializer deserializer) {
    var json = JsonElement.Parse($$"""{"key":"{{TrackedGuid.New().Value}}"}""");
    deserializer.Payloads[json.GetProperty("key").GetString()!] = payload;
    return new OutboxMessage {
      MessageId = TrackedGuid.New().Value,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.New(),
        Payload = json,
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
      EnvelopeType = "envelope",
      MessageType = TypeNameFormatter.Format(payload.GetType()),
      StreamId = _stream,
      IsEvent = true,
    };
  }

  /// <summary>A fold that records what it was asked for.</summary>
  internal sealed class OptionsFold : IPerspectiveStreamFold<RbModel> {
    public RbModel? Result { get; init; }
    public long? Version { get; init; }
    public List<Guid> StreamIds { get; } = [];
    public List<StreamFoldOptions> Options { get; } = [];
    public List<IReadOnlyList<PendingStreamEvent>> Pending { get; } = [];
    public IReadOnlyList<Type> EventTypes { get; } = [typeof(RbMarked), typeof(RbOther)];

    public Task<RbModel?> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException("the stream model asks with options");

    public Task<StreamFold<RbModel>> FoldAsync(Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options,
        CancellationToken cancellationToken = default) {
      StreamIds.Add(streamId);
      Options.Add(options);
      Pending.Add(pendingEvents);
      return Task.FromResult(new StreamFold<RbModel>(Result) { StreamVersion = options.ReadsStreamVersion ? Version : null });
    }
  }

  /// <summary>An accessor holding one fixed context.</summary>
  internal sealed class FixedScopeAccessor : IScopeContextAccessor {
    public IScopeContext? Current { get; set; }
    public IMessageContext? InitiatingContext { get; set; }
  }

  /// <summary>Deserializes the payloads the test minted, by the key each JSON payload carries.</summary>
  internal sealed class KeyedDeserializer : ILifecycleMessageDeserializer {
    public Dictionary<string, object> Payloads { get; } = [];

    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) =>
      Payloads[jsonElement.GetProperty("key").GetString()!];

    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => throw new NotSupportedException();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => throw new NotSupportedException();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => throw new NotSupportedException();
  }
}
