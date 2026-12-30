// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #3241: <c>MapWhizbangStorageChanges</c> carries a provider's POST and OPTIONS requests to its source and the source's
/// status, headers and body back, says it is mapped, and is not exempt from the availability gate: a provider told 503
/// delivers later.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/StorageChangeEndpoints.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-webhook-source</docs>
public class StorageChangeEndpointsTests {
  [Test]
  public async Task TheEndpoint_CarriesTheRequestToTheSource_AndItsAnswerBackAsync() {
    var source = new AnsweringSource();
    var exemptions = new WhizbangAvailabilityExemptions();
    using var host = _host(source, s => s.AddSingleton(exemptions), static e => e.MapWhizbangStorageChanges());
    await host.StartAsync();
    var client = host.GetTestClient();
    client.DefaultRequestHeaders.Add("X-Proof", "p1");

    using var posted = await client.PostAsync("/whizbang/storage-changes", new StringContent("the body", Encoding.UTF8, "application/json"));
    using var options = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/whizbang/storage-changes"));
    using var got = await client.GetAsync("/whizbang/storage-changes");

    await Assert.That(source.Seen).IsEquivalentTo(["POST p1 - the body", "OPTIONS p1 - "], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((int)posted.StatusCode).IsEqualTo(202);
    await Assert.That(await posted.Content.ReadAsStringAsync()).IsEqualTo("{\"a\":1}");
    await Assert.That(posted.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
    await Assert.That(options.Headers.GetValues("X-Answer").Single()).IsEqualTo("yes");
    await Assert.That(await options.Content.ReadAsStringAsync()).IsEqualTo("");
    await Assert.That(got.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
    await Assert.That(host.Services.GetRequiredService<StorageChangeWebhooks>().IsMapped).IsTrue();
    await Assert.That(exemptions.IsExempt("/whizbang/storage-changes")).IsFalse()
      .Because("while the service cannot save, the availability gate answers 503 and the provider delivers later");
    await host.StopAsync();
  }

  [Test]
  public async Task TheEndpoint_IsServedOnItsOwnRoute_AndRefusesANullBuilderAndAnEmptyRouteAsync() {
    ArgumentException? refused = null;
    using var host = _host(new AnsweringSource(), static _ => { }, e => {
      e.MapWhizbangStorageChanges("/hooks/storage");
      try {
        e.MapWhizbangStorageChanges("");
      } catch (ArgumentException ex) {
        refused = ex;
      }
    });
    await host.StartAsync();

    using var posted = await host.GetTestClient().PostAsync("/hooks/storage", new StringContent("x"));

    await Assert.That((int)posted.StatusCode).IsEqualTo(202);
    await Assert.That(refused).IsNotNull();
    await Assert.That(() => StorageChangeEndpoints.MapWhizbangStorageChanges(null!)).Throws<ArgumentNullException>();
    await host.StopAsync();
  }

  private static IHost _host(IStorageChangeSource source, Action<IServiceCollection> services, Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder> map) =>
    new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddLogging();
          s.AddWhizbangStorageChanges();
          s.AddSingleton(source);
          services(s);
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(map);
        });
      })
      .Build();

  /// <summary>Records each request, and answers a POST with a body and an OPTIONS with a header.</summary>
  private sealed class AnsweringSource : IStorageChangeWebhookSource {
    public List<string> Seen { get; } = [];
    public string Name => "answering";
    public string Provider => "p";
    public string Account => "a";
    public StorageChangeCapabilities Capabilities => StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push;

    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<StorageChangeWebhookResponse> HandleAsync(
        StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken) {
      using var reader = new StreamReader(request.Body);
      Seen.Add($"{request.Method} {request.Header("x-proof")} {request.Header("x-missing") ?? "-"} {await reader.ReadToEndAsync(cancellationToken)}");
      return request.Method == "POST"
        ? new StorageChangeWebhookResponse(202) { Json = "{\"a\":1}" }
        : new StorageChangeWebhookResponse(200) { Headers = new Dictionary<string, string> { ["X-Answer"] = "yes" } };
    }
  }
}
