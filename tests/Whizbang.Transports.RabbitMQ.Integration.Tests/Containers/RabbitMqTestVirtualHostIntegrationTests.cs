// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

#pragma warning disable CA1707 // Test method names use underscores by convention

namespace Whizbang.Transports.RabbitMQ.Integration.Tests.Containers;

/// <summary>
/// A fixture's own virtual host against the shared broker (#2973): disposing leaves nothing behind, and a later run removes
/// what a killed one left.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/RabbitMqTestVirtualHost.cs</code-under-test>
/// <code-under-test>src/Whizbang.Testing/Containers/SharedRabbitMqContainer.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
[Timeout(90_000)]
public class RabbitMqTestVirtualHostIntegrationTests {
  [Test]
  public async Task Dispose_DeletesTheHostWithEverythingInItAsync(CancellationToken cancellationToken) {
    var host = await SharedRabbitMqContainer.CreateVirtualHostAsync("dispose", cancellationToken: cancellationToken);
    await using (var connection = await new ConnectionFactory { Uri = new Uri(host.ConnectionString) }.CreateConnectionAsync(cancellationToken)) {
      await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
      _ = await channel.QueueDeclareAsync("left-behind", durable: true, exclusive: false, autoDelete: false, cancellationToken: cancellationToken);
    }
    using var management = _management();
    await Assert.That(await _existsAsync(management, host.Name, cancellationToken)).IsTrue();

    await host.DisposeAsync();

    await Assert.That(await _existsAsync(management, host.Name, cancellationToken)).IsFalse();
  }

  /// <summary>
  /// A stand-in for a killed run's host: named as this feature names one, with a creation time a year back. The age is the
  /// default one, because this broker is shared: a shorter one could take another run's host.
  /// </summary>
  [Test]
  public async Task RemoveAbandoned_RemovesAKilledRunsHostAndKeepsTheOthersAsync(CancellationToken cancellationToken) {
    await using var live = await SharedRabbitMqContainer.CreateVirtualHostAsync("live", cancellationToken: cancellationToken);
    using var management = _management();
    var killed = $"{RabbitMqTestVirtualHost.NAME_PREFIX}killed-{DateTimeOffset.UtcNow.AddYears(-1):yyyyMMddHHmmss}-{Guid.NewGuid():N}";
    using (var created = await management.PutAsync($"/api/vhosts/{killed}", content: null, cancellationToken)) {
      _ = created.EnsureSuccessStatusCode();
    }

    _ = await RabbitMqTestVirtualHost.RemoveAbandonedAsync(SharedRabbitMqContainer.ManagementApiUri,
      new Uri(SharedRabbitMqContainer.DefaultVirtualHostConnectionString), new RabbitMqTestVirtualHostOptions().StaleAfter, cancellationToken);

    // Another run's cleanup may have removed it first, so what is asserted is that it is gone, not who removed it.
    await Assert.That(await _existsAsync(management, killed, cancellationToken)).IsFalse();
    await Assert.That(await _existsAsync(management, live.Name, cancellationToken)).IsTrue();
    await Assert.That(await _existsAsync(management, "/", cancellationToken)).IsTrue();
  }

  private static async Task<bool> _existsAsync(HttpClient management, string name, CancellationToken cancellationToken) {
    using var answer = await management.GetAsync($"/api/vhosts/{Uri.EscapeDataString(name)}", cancellationToken);
    if (answer.StatusCode == HttpStatusCode.NotFound) {
      return false;
    }
    _ = answer.EnsureSuccessStatusCode();
    return true;
  }

  private static HttpClient _management() {
    var management = new HttpClient { BaseAddress = SharedRabbitMqContainer.ManagementApiUri };
    management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("guest:guest"u8.ToArray()));
    return management;
  }
}
