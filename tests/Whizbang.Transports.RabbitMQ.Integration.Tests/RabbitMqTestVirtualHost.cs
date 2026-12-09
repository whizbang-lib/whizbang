// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// A virtual host of a test's own on the shared broker, deleted with every queue and exchange in it when the test is done.
/// The shared container outlives every test process, so what a test declares on the default virtual host stays there:
/// a durable queue bound to a broker-wide topic keeps collecting what later tests broadcast on it, and a broadcast reaches
/// every queue other suites bound there. A test that broadcasts on a broker-wide topic (the operating-mode control
/// topic's fleet requests reach every service) runs here, so nothing it sends or declares reaches another suite.
/// </summary>
internal sealed class RabbitMqTestVirtualHost : IAsyncDisposable {
  private readonly HttpClient _management;
  private readonly string _name;

  private RabbitMqTestVirtualHost(HttpClient management, string name, string connectionString) {
    _management = management;
    _name = name;
    ConnectionString = connectionString;
  }

  /// <summary>The connection string to the virtual host, with the shared broker's address and credentials.</summary>
  public string ConnectionString { get; }

  /// <summary>Creates the virtual host and grants the broker's user everything in it. A failure is fatal: a test that
  /// fell back to the default virtual host would broadcast to every other suite.</summary>
  public static async Task<RabbitMqTestVirtualHost> CreateAsync(string name, CancellationToken cancellationToken) {
    var broker = new Uri(SharedRabbitMqContainer.ConnectionString);
    var management = new HttpClient { BaseAddress = SharedRabbitMqContainer.ManagementApiUri };
    try {
      management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
        Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.UnescapeDataString(broker.UserInfo))));
      var path = Uri.EscapeDataString(name);
      using (var created = await management.PutAsync($"/api/vhosts/{path}", content: null, cancellationToken)) {
        created.EnsureSuccessStatusCode();
      }
      var user = Uri.EscapeDataString(Uri.UnescapeDataString(broker.UserInfo.Split(':')[0]));
      using var permissions = new StringContent("""{"configure":".*","write":".*","read":".*"}""", Encoding.UTF8, "application/json");
      using (var granted = await management.PutAsync($"/api/permissions/{path}/{user}", permissions, cancellationToken)) {
        granted.EnsureSuccessStatusCode();
      }
      return new RabbitMqTestVirtualHost(management, name, new UriBuilder(broker) { Path = "/" + path }.Uri.ToString());
    } catch {
      management.Dispose();
      throw;
    }
  }

  /// <summary>Deletes the virtual host. A failure is written with the host's name, so a leftover is traceable; it is not
  /// thrown, so disposing never masks the result of the test that just ran.</summary>
  public async ValueTask DisposeAsync() {
    try {
      using var deleted = await _management.DeleteAsync($"/api/vhosts/{Uri.EscapeDataString(_name)}");
      if (!deleted.IsSuccessStatusCode && deleted.StatusCode != HttpStatusCode.NotFound) {
        Console.WriteLine($"[RabbitMqTestVirtualHost] Deleting virtual host {_name} answered {(int)deleted.StatusCode}; it is left on the broker");
      }
    } catch (HttpRequestException ex) {
      Console.WriteLine($"[RabbitMqTestVirtualHost] Deleting virtual host {_name} failed ({ex.Message}); it is left on the broker");
    } finally {
      _management.Dispose();
    }
  }
}
