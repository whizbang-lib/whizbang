// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Lenses;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.SignalR.Hooks;

namespace Whizbang.SignalR.Tests.Hooks;

/// <summary>
/// Tests for <see cref="SignalRNotificationHook{THub}"/>.
/// Validates SignalR notification sending for tagged messages.
/// </summary>
/// <tests>Whizbang.SignalR/Hooks/SignalRNotificationHook.cs</tests>
[Category("SignalR")]
[Category("Hooks")]
public class SignalRNotificationHookTests {
  [Test]
  public async Task OnTaggedMessage_SendsNothing_WhenNoGroupSpecifiedAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, object? Notification)>();
    var mockClients = new MockHubClients(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var attribute = new SignalTagAttribute {
      Tag = "test-notification",
      Priority = SignalPriority.Normal
    };
    var message = new TestOrderEvent { OrderId = Guid.NewGuid(), Amount = 100m };
    var payload = JsonSerializer.SerializeToElement(message);
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestOrderEvent),
      Payload = payload
    };

    // Act
    var result = await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert: no group is not a broadcast
    await Assert.That(result).IsNull();
    await Assert.That(sentNotifications.Count).IsEqualTo(0);
  }

  [Test]
  public async Task OnTaggedMessage_SendsToGroup_WhenGroupSpecifiedAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, object? Notification, string? Group)>();
    var mockClients = new MockHubClientsWithGroup(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var attribute = new SignalTagAttribute {
      Tag = "order-shipped",
      Group = "customer-group",
      Priority = SignalPriority.High
    };
    var message = new TestOrderEvent { OrderId = Guid.NewGuid(), Amount = 250m };
    var payload = JsonSerializer.SerializeToElement(message);
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestOrderEvent),
      Payload = payload
    };

    // Act
    var result = await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert
    await Assert.That(result).IsNull();
    await Assert.That(sentNotifications.Count).IsEqualTo(1);
    await Assert.That(sentNotifications[0].Group).IsEqualTo("customer-group");
  }

  [Test]
  public async Task OnTaggedMessage_ResolvesGroupPlaceholders_FromPayloadAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, object? Notification, string? Group)>();
    var mockClients = new MockHubClientsWithGroup(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var customerId = Guid.NewGuid();
    var attribute = new SignalTagAttribute {
      Tag = "order-update",
      Group = "customer-{CustomerId}",
      Priority = SignalPriority.Normal
    };
    var message = new TestCustomerEvent { CustomerId = customerId, Name = "Test Customer" };
    var payload = JsonSerializer.SerializeToElement(message);
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestCustomerEvent),
      Payload = payload
    };

    // Act
    await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert
    await Assert.That(sentNotifications[0].Group).IsEqualTo($"customer-{customerId}");
  }

  [Test]
  public async Task OnTaggedMessage_ResolvesGroupPlaceholders_FromScopeAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, object? Notification, string? Group)>();
    var mockClients = new MockHubClientsWithGroup(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var attribute = new SignalTagAttribute {
      Tag = "tenant-notification",
      Group = "tenant-{TenantId}",
      Priority = SignalPriority.Normal
    };
    var message = new TestOrderEvent { OrderId = Guid.NewGuid(), Amount = 100m };
    var payload = JsonSerializer.SerializeToElement(message);
    var scope = new ScopeContext {
      Scope = new PerspectiveScope { TenantId = "tenant-123" },
      Roles = new HashSet<string>(),
      Permissions = new HashSet<Permission>(),
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
      Claims = new Dictionary<string, string>()
    };
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestOrderEvent),
      Payload = payload,
      Scope = scope
    };

    // Act
    await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert
    await Assert.That(sentNotifications[0].Group).IsEqualTo("tenant-tenant-123");
  }

  [Test]
  public async Task OnTaggedMessage_IncludesCorrectPriority_InNotificationAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, NotificationMessage? Notification)>();
    var mockClients = new MockHubClientsCapture(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var attribute = new SignalTagAttribute {
      Tag = "critical-alert",
      Group = "all",
      Priority = SignalPriority.Critical
    };
    var message = new TestOrderEvent { OrderId = Guid.NewGuid(), Amount = 100m };
    var payload = JsonSerializer.SerializeToElement(message);
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestOrderEvent),
      Payload = payload
    };

    // Act
    await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert
    await Assert.That(sentNotifications[0].Notification!.Priority).IsEqualTo("Critical");
    await Assert.That(sentNotifications[0].Notification!.Tag).IsEqualTo("critical-alert");
  }

  [Test]
  public async Task OnTaggedMessage_IncludesMessageType_InNotificationAsync() {
    // Arrange
    var sentNotifications = new List<(string Method, NotificationMessage? Notification)>();
    var mockClients = new MockHubClientsCapture(sentNotifications);
    var mockHubContext = new MockHubContext<TestHub>(mockClients);
    var hook = new SignalRNotificationHook<TestHub>(mockHubContext);

    var attribute = new SignalTagAttribute {
      Tag = "test-tag",
      Group = "all",
      Priority = SignalPriority.Normal
    };
    var message = new TestOrderEvent { OrderId = Guid.NewGuid(), Amount = 100m };
    var payload = JsonSerializer.SerializeToElement(message);
    var context = new TagContext<SignalTagAttribute> {
      Attribute = attribute,
      Message = message,
      MessageType = typeof(TestOrderEvent),
      Payload = payload
    };

    // Act
    await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    // Assert
    await Assert.That(sentNotifications[0].Notification!.MessageType).IsEqualTo("TestOrderEvent");
  }

  [Test]
  public async Task OnTaggedMessage_ARowTheMessageCarries_ReachesClientsWithNoStorageKeyAndNoSentinelAsync() {
    // #3319: a perspective row's soft-delete key is a public property only so native AOT can map it. A notification
    // carries the message as serialized, which never writes the key, so neither it nor the live record's sentinel
    // reaches a SignalR client.
    var sentNotifications = new List<(string Method, NotificationMessage? Notification)>();
    var hook = new SignalRNotificationHook<TestHub>(new MockHubContext<TestHub>(new MockHubClientsCapture(sentNotifications)));
    var message = new TestRowEvent {
      Row = new PerspectiveRow<TestRowModel> {
        Id = Whizbang.Core.ValueObjects.TrackedGuid.New(),
        Data = new TestRowModel { Name = "live" },
        Metadata = new PerspectiveMetadata(),
        Scope = new PerspectiveScope(),
        Version = 1,
      },
    };
    var context = new TagContext<SignalTagAttribute> {
      Attribute = new SignalTagAttribute { Tag = "row-changed", Group = "all", Priority = SignalPriority.Normal },
      Message = message,
      MessageType = typeof(TestRowEvent),
      Payload = JsonSerializer.SerializeToElement(message)
    };

    await hook.OnTaggedMessageAsync(context, CancellationToken.None);

    var sent = JsonSerializer.Serialize(sentNotifications.Single().Notification);
    await Assert.That(sent).DoesNotContain(Whizbang.Core.Perspectives.PerspectiveLives.KEY_MEMBER, StringComparison.OrdinalIgnoreCase);
    await Assert.That(sent).DoesNotContain(Guid.Empty.ToString()).Because("the sentinel never surfaces");
    await Assert.That(sent).Contains("\"DeletedId\":null").Because("the row's public surface is unchanged");
  }

  [Test]
  public async Task Constructor_ThrowsArgumentNullException_WhenHubContextIsNullAsync() {
    // Act & Assert
    await Assert.That(() => new SignalRNotificationHook<TestHub>(null!)).Throws<ArgumentNullException>();
  }

  // Test types
  private sealed record TestOrderEvent {
    public required Guid OrderId { get; init; }
    public required decimal Amount { get; init; }
  }

  private sealed record TestCustomerEvent {
    public required Guid CustomerId { get; init; }
    public required string Name { get; init; }
  }

  // Test hub
  private sealed record TestRowModel {
    public string Name { get; init; } = "";
  }

  private sealed record TestRowEvent {
    public required PerspectiveRow<TestRowModel> Row { get; init; }
  }

  private sealed class TestHub : Hub;

  // Mock implementations
  private sealed class MockHubContext<THub>(IHubClients clients) : IHubContext<THub> where THub : Hub {
    public IHubClients Clients { get; } = clients;
    public IGroupManager Groups => throw new NotImplementedException();
  }

  private sealed class MockHubClients(List<(string, object?)> sent) : IHubClients {
    private readonly List<(string Method, object? Notification)> _sent = sent;

    public IClientProxy All => new MockClientProxy(_sent);
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy Client(string connectionId) => throw new NotImplementedException();
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotImplementedException();
    public IClientProxy Group(string groupName) => throw new NotImplementedException();
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotImplementedException();
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy User(string userId) => throw new NotImplementedException();
    public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotImplementedException();
  }

  private sealed class MockHubClientsWithGroup(List<(string, object?, string?)> sent) : IHubClients {
    private readonly List<(string Method, object? Notification, string? Group)> _sent = sent;

    public IClientProxy All => new MockClientProxyWithGroup(_sent, null);
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy Client(string connectionId) => throw new NotImplementedException();
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotImplementedException();
    public IClientProxy Group(string groupName) => new MockClientProxyWithGroup(_sent, groupName);
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotImplementedException();
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy User(string userId) => throw new NotImplementedException();
    public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotImplementedException();
  }

  private sealed class MockHubClientsCapture(List<(string, NotificationMessage?)> sent) : IHubClients {
    private readonly List<(string Method, NotificationMessage? Notification)> _sent = sent;

    public IClientProxy All => new MockClientProxyCapture(_sent);
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy Client(string connectionId) => throw new NotImplementedException();
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotImplementedException();
    public IClientProxy Group(string groupName) => new MockClientProxyCapture(_sent);
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotImplementedException();
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotImplementedException();
    public IClientProxy User(string userId) => throw new NotImplementedException();
    public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotImplementedException();
  }

  private sealed class MockClientProxy(List<(string, object?)> sent) : IClientProxy {
    private readonly List<(string Method, object? Notification)> _sent = sent;

    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) {
      _sent.Add((method, args.Length > 0 ? args[0] : null));
      return Task.CompletedTask;
    }
  }

  private sealed class MockClientProxyWithGroup(List<(string, object?, string?)> sent, string? group) : IClientProxy {
    private readonly List<(string Method, object? Notification, string? Group)> _sent = sent;
    private readonly string? _group = group;

    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) {
      _sent.Add((method, args.Length > 0 ? args[0] : null, _group));
      return Task.CompletedTask;
    }
  }

  private sealed class MockClientProxyCapture(List<(string, NotificationMessage?)> sent) : IClientProxy {
    private readonly List<(string Method, NotificationMessage? Notification)> _sent = sent;

    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) {
      _sent.Add((method, args.Length > 0 ? args[0] as NotificationMessage : null));
      return Task.CompletedTask;
    }
  }
}
