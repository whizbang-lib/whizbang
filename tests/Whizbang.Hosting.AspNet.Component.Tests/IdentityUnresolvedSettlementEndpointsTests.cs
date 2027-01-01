// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Hosting.AspNet;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #3070 follow-up: the opt-in operator endpoint that settles the identity-unresolved rows of an origin that will never
/// name its children's ids. A body becomes an <see cref="IdentityUnresolvedSettlementRequest"/>; a settled call answers 200
/// with what it settled, what is left and the cursor to resume from, and a refused or unreadable one 400 with the reason.
/// The route group is returned so the host can require authorization, as with the other integrity operator endpoints.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/IdentityUnresolvedSettlementEndpoints.cs</code-under-test>
public class IdentityUnresolvedSettlementEndpointsTests {
  private const string PREFIX = "/whizbang/integrity/identity-unresolved";
  private static readonly Guid _origin = Guid.Parse("0199a1b2-0000-7000-8000-0000000000aa");
  private static readonly Guid _stream = Guid.Parse("0199a1b2-0000-7000-8000-0000000000bb");

  [Test]
  public async Task Post_ReachesTheApi_AndAnswersOkWithWhatWasSettledAndTheCursorAsync() {
    var api = new FakeSettlement {
      Result = new IdentityUnresolvedSettlementResult {
        Settled = 2,
        Remaining = 5,
        NextCursor = new IdentityUnresolvedSettlementCursor(_stream, "", "Contracts.A"),
      },
    };
    using var host = await _startAsync(api);

    var response = await _postAsync(host, PREFIX + "/settle", $$$"""
      {"originServiceId":"{{{_origin}}}","reason":"the service was retired","requestedBy":"operator-a","maxRows":2,
       "cursor":{"streamId":"{{{_stream}}}","tenantScope":"t-1","eventType":"Contracts.B"}}
      """);

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    var request = api.Requests.Single();
    await Assert.That(request.OriginServiceId).IsEqualTo(_origin);
    await Assert.That(request.Reason).IsEqualTo("the service was retired");
    await Assert.That(request.RequestedBy).IsEqualTo("operator-a");
    await Assert.That(request.MaxRows).IsEqualTo(2);
    await Assert.That(request.Cursor).IsEqualTo(new IdentityUnresolvedSettlementCursor(_stream, "t-1", "Contracts.B"));
    var body = await response.Content.ReadAsStringAsync();
    await Assert.That(body).Contains("\"settled\":2").And.Contains("\"remaining\":5").And.Contains(_stream.ToString());
  }

  [Test]
  public async Task Post_WithoutBoundsOrCursor_AsksForTheDefaultBound_FromTheStartAsync() {
    var api = new FakeSettlement();
    using var host = await _startAsync(api, "/ops/identity");

    var response = await _postAsync(host, "/ops/identity/settle", $$"""{"originServiceId":"{{_origin}}","reason":"r","requestedBy":"o"}""");

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(api.Requests.Single().MaxRows).IsEqualTo(IdentityUnresolvedSettlementRequest.DEFAULT_MAX_ROWS);
    await Assert.That(api.Requests.Single().Cursor).IsNull();

    _ = await _postAsync(host, "/ops/identity/settle",
      $$$"""{"originServiceId":"{{{_origin}}}","reason":"r","requestedBy":"o","cursor":{"streamId":"{{{_stream}}}"}}""");
    await Assert.That(api.Requests[1].Cursor).IsEqualTo(new IdentityUnresolvedSettlementCursor(_stream, "", ""))
      .Because("a cursor's tenant and type default to empty, as the ledger stores an unscoped row");
  }

  [Test]
  public async Task Post_ARefusedOrUnreadableRequest_AnswersBadRequestAsync() {
    var api = new FakeSettlement { Throw = new ArgumentException("A reason is required.") };
    using var host = await _startAsync(api);

    var refused = await _postAsync(host, PREFIX + "/settle", "null");
    var unreadable = await _postAsync(host, PREFIX + "/settle", "{not json");

    await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("A reason is required.");
    await Assert.That(api.Requests.Single().Reason).IsEqualTo("").Because("a null body reaches the API as an empty request");
    await Assert.That(api.Requests.Single().OriginServiceId).IsEqualTo(Guid.Empty);
    await Assert.That(unreadable.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
  }

  [Test]
  public async Task Map_RejectsANullBuilderOrAnEmptyPrefixAsync() {
    await using var services = new ServiceCollection().AddRouting().BuildServiceProvider();

    await Assert.That(() => ((IEndpointRouteBuilder)null!).MapWhizbangIdentityUnresolvedSettlementEndpoints()).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => new RouteBuilderStub(services).MapWhizbangIdentityUnresolvedSettlementEndpoints("")).ThrowsExactly<ArgumentException>();
  }

  private static async Task<HttpResponseMessage> _postAsync(IHost host, string path, string json) {
    using var content = new StringContent(json, Encoding.UTF8, "application/json");
    return await host.GetTestClient().PostAsync(path, content);
  }

  private static async Task<IHost> _startAsync(FakeSettlement api, string prefix = PREFIX) {
    var host = new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddSingleton<IIdentityUnresolvedSettlement>(api);
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(e => e.MapWhizbangIdentityUnresolvedSettlementEndpoints(prefix));
        });
      })
      .Build();
    await host.StartAsync();
    return host;
  }

  private sealed class RouteBuilderStub(IServiceProvider services) : IEndpointRouteBuilder {
    public IServiceProvider ServiceProvider { get; } = services;
    public ICollection<EndpointDataSource> DataSources { get; } = [];
    public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
  }

  private sealed class FakeSettlement : IIdentityUnresolvedSettlement {
    public List<IdentityUnresolvedSettlementRequest> Requests { get; } = [];
    public IdentityUnresolvedSettlementResult Result { get; init; } = new();
    public Exception? Throw { get; init; }

    public Task<IdentityUnresolvedSettlementResult> SettleAsync(IdentityUnresolvedSettlementRequest request,
        CancellationToken cancellationToken = default) {
      Requests.Add(request);
      return Throw is null ? Task.FromResult(Result) : Task.FromException<IdentityUnresolvedSettlementResult>(Throw);
    }
  }
}
