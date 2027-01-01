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
/// #3184: the opt-in operator endpoints over a store's legacy composite children, beside the exclusion, settlement and
/// redelivery operator endpoints. <c>GET</c> answers the identification; <c>POST /clear</c> is report-only unless the body
/// says <c>apply</c>, answering 200 with what would be excluded or 202 with the queued request that reverses it, and 400
/// for a refused or unreadable request.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/LegacyCompositeChildEndpoints.cs</code-under-test>
public class LegacyCompositeChildEndpointsTests {
  private const string PREFIX = "/whizbang/integrity/legacy-children";
  private static readonly Guid _origin = Guid.Parse("0199a1b2-0000-7000-8000-0000000000aa");
  private static readonly Guid _child = Guid.Parse("0199a1b2-0000-7000-8000-0000000000cc");
  private static readonly Guid _request = Guid.Parse("0199a1b2-0000-7000-8000-0000000000dd");

  [Test]
  public async Task Get_AnswersTheIdentification_ForEveryOriginOrOneAsync() {
    var api = new FakeChildren {
      Report = new LegacyCompositeChildReport {
        Counts = [new(_origin, "tenant-a", "Contracts.A", LegacyCompositeChildState.EligibleDuplicate, 3, [_child])],
        Truncated = true,
      },
    };
    using var host = await _startAsync(api);

    var all = await host.GetTestClient().GetAsync(PREFIX);
    var one = await host.GetTestClient().GetAsync($"{PREFIX}?origin={_origin}");

    await Assert.That(all.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(all.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
    await Assert.That(await all.Content.ReadAsStringAsync())
      .Contains("\"state\":\"EligibleDuplicate\"").And.Contains("\"count\":3").And.Contains(_child.ToString())
      .And.Contains("\"truncated\":true");
    await Assert.That(one.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(api.Identified).IsEquivalentTo([(Guid?)null, _origin]);
  }

  [Test]
  public async Task Get_AnOriginThatIsNoServiceId_AnswersBadRequestAsync() {
    var api = new FakeChildren();
    using var host = await _startAsync(api);

    var response = await host.GetTestClient().GetAsync($"{PREFIX}?origin=not-a-guid");

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(api.Identified).IsEmpty();
  }

  [Test]
  public async Task Clear_WithoutApply_IsAReport_AndAnswersOkWithWhatWouldBeExcludedAsync() {
    var api = new FakeChildren {
      Result = new LegacyDuplicateCleanupResult { Outcomes = [new IntegrityExclusionOutcome(_origin, "marked", 2)] },
    };
    using var host = await _startAsync(api, "/ops/legacy");

    var response = await _postAsync(host, "/ops/legacy/clear", """{"requestedBy":"operator-a"}""");

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    var request = api.Requests.Single();
    await Assert.That(request.Apply).IsFalse().Because("the endpoint, like the API, reports unless asked to apply");
    await Assert.That(request.RequestedBy).IsEqualTo("operator-a");
    await Assert.That(request.Reason).IsEqualTo(LegacyDuplicateCleanupRequest.DEFAULT_REASON);
    await Assert.That(request.OriginServiceId).IsNull();
    await Assert.That(await response.Content.ReadAsStringAsync()).Contains("\"outcome\":\"marked\"").And.Contains("\"count\":2");
  }

  [Test]
  public async Task Clear_WithApply_QueuesIt_AndAnswersAcceptedWithTheRequestAsync() {
    var api = new FakeChildren { Result = new LegacyDuplicateCleanupResult { Applied = true, RequestId = _request } };
    using var host = await _startAsync(api);

    var response = await _postAsync(host, PREFIX + "/clear",
      $$"""{"requestedBy":"operator-a","reason":"runbook step 4","originServiceId":"{{_origin}}","apply":true}""");

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
    var request = api.Requests.Single();
    await Assert.That(request.Apply).IsTrue();
    await Assert.That(request.Reason).IsEqualTo("runbook step 4");
    await Assert.That(request.OriginServiceId).IsEqualTo(_origin);
    await Assert.That(await response.Content.ReadAsStringAsync()).Contains(_request.ToString());
  }

  [Test]
  public async Task Clear_ARefusedOrUnreadableRequest_AnswersBadRequestAsync() {
    var api = new FakeChildren { Throw = new ArgumentException("Who asked is required.") };
    using var host = await _startAsync(api);

    var refused = await _postAsync(host, PREFIX + "/clear", "null");
    var unreadable = await _postAsync(host, PREFIX + "/clear", "{not json");

    await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("Who asked is required.");
    await Assert.That(api.Requests.Single().RequestedBy).IsEqualTo("").Because("a null body reaches the API as an empty request");
    await Assert.That(unreadable.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
  }

  [Test]
  public async Task Map_RejectsANullBuilderOrAnEmptyPrefixAsync() {
    await using var services = new ServiceCollection().AddRouting().BuildServiceProvider();

    await Assert.That(() => ((IEndpointRouteBuilder)null!).MapWhizbangLegacyCompositeChildEndpoints()).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => new RouteBuilderStub(services).MapWhizbangLegacyCompositeChildEndpoints("")).ThrowsExactly<ArgumentException>();
  }

  private static async Task<HttpResponseMessage> _postAsync(IHost host, string path, string json) {
    using var content = new StringContent(json, Encoding.UTF8, "application/json");
    return await host.GetTestClient().PostAsync(path, content);
  }

  private static async Task<IHost> _startAsync(FakeChildren api, string prefix = PREFIX) {
    var host = new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddSingleton<ILegacyCompositeChildren>(api);
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(e => e.MapWhizbangLegacyCompositeChildEndpoints(prefix));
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

  private sealed class FakeChildren : ILegacyCompositeChildren {
    public List<Guid?> Identified { get; } = [];
    public List<LegacyDuplicateCleanupRequest> Requests { get; } = [];
    public LegacyCompositeChildReport Report { get; init; } = new();
    public LegacyDuplicateCleanupResult Result { get; init; } = new();
    public Exception? Throw { get; init; }

    public Task<LegacyCompositeChildReport> IdentifyAsync(Guid? originServiceId = null, CancellationToken cancellationToken = default) {
      Identified.Add(originServiceId);
      return Task.FromResult(Report);
    }

    public Task<LegacyDuplicateCleanupResult> ClearDuplicatesAsync(LegacyDuplicateCleanupRequest request,
        CancellationToken cancellationToken = default) {
      Requests.Add(request);
      return Throw is null ? Task.FromResult(Result) : Task.FromException<LegacyDuplicateCleanupResult>(Throw);
    }
  }
}
