// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ECommerce.BFF.API.Component.Tests;

/// <summary>
/// The BFF starts (#3143, #3144): its registrations, the same method Program.cs calls, build under the container
/// validation Development runs, and every endpoint's dependencies resolve. Two defects stopped it from starting with
/// every other test green: the order endpoints read a read model nothing registered a lens query for, and the event
/// consumer was hosted without the registrations it needs. Resolving builds the read-model contexts but opens no
/// connection, so no database or broker is needed.
/// </summary>
[NotInParallel("BffComposition")]
public class BffCompositionTests {

  [Test]
  public async Task Registrations_BuildUnderDevelopmentValidationAsync() {
    await using var app = _build();

    await Assert.That(app.Environment.IsDevelopment()).IsTrue()
      .Because("Development is the environment that validates the whole container when it is built");
  }

  [Test]
  public async Task EveryEndpoint_ResolvesItsDependenciesAsync() {
    await using var app = _build();
    var endpoints = typeof(BffServiceRegistration).Assembly.GetTypes()
      .Where(static t => t is { IsClass: true, IsAbstract: false } && typeof(BaseEndpoint).IsAssignableFrom(t))
      .ToList();
    await Assert.That(endpoints.Count).IsGreaterThanOrEqualTo(14)
      .Because("the scan must find the endpoints, or the loop below proves nothing");

    using var scope = app.Services.CreateScope();
    var unresolved = new List<string>();
    foreach (var endpoint in endpoints) {
      // IL2075: this test reads the endpoints' constructors by reflection on purpose; it runs on the JIT, never trimmed.
#pragma warning disable IL2075
      var dependencies = endpoint.GetConstructors().Single().GetParameters().Select(static p => p.ParameterType);
#pragma warning restore IL2075
      foreach (var dependency in dependencies) {
        try {
          if (scope.ServiceProvider.GetService(dependency) is null) {
            unresolved.Add($"{endpoint.FullName}: {dependency.Name} is not registered");
          }
        } catch (InvalidOperationException ex) {
          unresolved.Add($"{endpoint.FullName}: {dependency.Name}: {ex.Message}");
        }
      }
    }

    await Assert.That(unresolved).IsEmpty();
  }

  [Test]
  public async Task TheEventConsumer_SubscribesToWhereTheOtherServicesPublishTheirEventsAsync() {
    await using var app = _build();

    var options = app.Services.GetRequiredService<Whizbang.Core.Workers.TransportConsumerOptions>();
    var addresses = options.Destinations.ConvertAll(static d => d.Address);

    await Assert.That(addresses).Contains("ecommerce.contracts.events")
      .Because("every service publishes its events to the topic of the events' namespace, and the BFF's perspectives read them");
    await Assert.That(addresses.Intersect(["products", "orders", "payments", "shipping"])).IsEmpty()
      .Because("nothing publishes to those names: a subscription there never receives and, on RabbitMQ, never becomes ready");
  }

  [Test]
  public async Task TheEventConsumer_SubscribesToExactlyWhatTheAppHostDeclaresForTheBffAsync() {
    await using var app = _build();

    var options = app.Services.GetRequiredService<Whizbang.Core.Workers.TransportConsumerOptions>();
    var addresses = options.Destinations.Select(static d => d.Address).Distinct().ToList();

    // The control inbox carries the service's own name, which here is the test host's: checked by its prefix.
    const string CONTROL_INBOX = "inbox.whizbang.service.";
    await Assert.That(addresses.Count(static a => a.StartsWith(CONTROL_INBOX, StringComparison.Ordinal))).IsEqualTo(1);
    await Assert.That(addresses.Where(static a => !a.StartsWith(CONTROL_INBOX, StringComparison.Ordinal)))
      .IsEquivalentTo(["ecommerce.contracts.events", "inbox.whizbang", "whizbang.core.perspectives"])
      .Because("these are the BFF's entries in the AppHost's FleetTopology table, beside the two topics every service "
        + "holds; the Azure Service Bus emulator has only what that table declares");
  }

  private static WebApplication _build() {
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      // Never connected to: resolving builds clients and contexts, it does not open them.
      ["ConnectionStrings:db"] = "Host=localhost;Database=bff;Username=bff;Password=bff",
      ["ConnectionStrings:servicebus"] = "Endpoint=sb://localhost/;SharedAccessKeyName=test;SharedAccessKey=test",
      ["ConnectionStrings:rabbitmq"] = "amqp://localhost",
    });
    builder.Services.AddBffServices(builder.Configuration);
    builder.Services.AddFastEndpoints();
    return builder.Build();
  }
}
