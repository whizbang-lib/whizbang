// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Component.Tests;

/// <summary>
/// #2852: the erasure feed through the central service. A service with <c>keys:read</c> reads the feed's head and the
/// erasures after its cursor; every key answer carries the head, and the client hands it to the service's follower, which
/// pulls and cascades at once, with no poll interval passing; each destroy names its audit record in the erasure it
/// appends.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralClientServiceCollectionExtensions.cs</code-under-test>
public class CentralErasureFeedTests {
  private static readonly Guid _subject = Guid.Parse("0193b0a0-0000-7000-8000-0000000000f1");

  private static async Task<HttpResponseMessage> _getAsync(CentralHost central, string pathAndQuery, string? token) {
    using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
    if (token is not null) {
      request.Headers.Authorization = new("Bearer", token);
    }
    return await central.Http.SendAsync(request);
  }

  [Test]
  public async Task AReader_FollowsTheFeedThroughTheCentralService_AndEveryKeyAnswerCarriesItsHeadAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    var store = orders.GetRequiredService<ISubjectKeyStore>();
    var personal = new SubjectKeyRef(_subject, "PersonalData");
    var financial = new SubjectKeyRef(_subject, "Financial");
    await store.GetOrCreateManyAsync([personal, financial]);

    var before = await store.GetErasureSequenceAsync();
    await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAsync(_subject, "PersonalData");
    var after = await store.GetErasureSequenceAsync();
    var erasures = await store.ReadErasuresAsync(0, 10);
    var none = await store.ReadErasuresAsync(1, 10);
    var token = await orders.GetRequiredService<ICentralTokenSource>().GetAccessTokenAsync();
    using var answered = await _getAsync(central, CentralRoutes.ERASURE_SEQUENCE, token);
    using var keyAnswer = new HttpRequestMessage(HttpMethod.Post, CentralRoutes.GET) {
      Content = JsonContent.Create(new { refs = new[] { new { subject = _subject, @class = "Financial" } } }),
    };
    keyAnswer.Headers.Authorization = new("Bearer", token);
    using var keys = await central.Http.SendAsync(keyAnswer);

    await Assert.That(before).IsEqualTo(0L);
    await Assert.That(after).IsEqualTo(1L);
    var erasure = erasures.Single();
    await Assert.That(erasure.Sequence).IsEqualTo(1L);
    await Assert.That(erasure.Removed).IsEquivalentTo([personal]);
    await Assert.That(erasure.Selector.Classes).IsEquivalentTo(["PersonalData"]);
    await Assert.That(none).IsEmpty();
    await Assert.That((await answered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("erasureSequence").GetInt64()).IsEqualTo(1L);
    await Assert.That((await keys.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("erasureSequence").GetInt64()).IsEqualTo(1L);
  }

  [Test]
  public async Task TheFeed_NeedsKeysRead_AndAReadThatIsNotACursorAndACount_IsABadRequestAsync() {
    await using var central = await CentralHost.StartAsync();
    var (reader, _) = await central.EnrollServiceAsync("reader", [CentralGrants.KEYS_READ]);
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    var token = await reader.GetRequiredService<ICentralTokenSource>().GetAccessTokenAsync();

    using var anonymous = await _getAsync(central, CentralRoutes.ERASURES, token: null);
    var forbidden = await Assert.That(async () => await eraser.GetRequiredService<ISubjectKeyStore>().GetErasureSequenceAsync())
      .Throws<CentralAccessDeniedException>();
    using var defaults = await _getAsync(central, CentralRoutes.ERASURES, token);
    using var capped = await _getAsync(central, $"{CentralRoutes.ERASURES}?after=0&max=100000", token);
    string[] bad = ["?after=-1", "?after=x", "?max=0", "?max=x", "?after=1&max=-5"];

    await Assert.That(anonymous.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    await Assert.That(forbidden!.Message).Contains("keys:read");
    await Assert.That(defaults.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(capped.StatusCode).IsEqualTo(HttpStatusCode.OK);
    foreach (var query in bad) {
      using var refused = await _getAsync(central, CentralRoutes.ERASURES + query, token);
      await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest).Because(query);
    }
  }

  [Test]
  public async Task ADestroy_NamesItsAuditRecordInTheErasureItAppendsAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([new SubjectKeyRef(_subject, "PersonalData")]);

    await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);
    var nothing = await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);

    var record = central.Registry.Destroys[0];
    await Assert.That(central.Store.RequestedBy[1]).IsEqualTo($"central-audit:{record.Id}");
    await Assert.That(nothing).IsEmpty();
    await Assert.That(central.Store.RequestedBy.Count).IsEqualTo(1).Because("a destroy that removed nothing appends no erasure");
  }

  [Test]
  public async Task AKeyAnswerCarryingAHigherHead_MakesTheFollowerCascadeAtOnce_WithNoPollIntervalPassingAsync() {
    // The central service and the service run on one fake clock: tokens are minted and checked on it, and the
    // follower's poll interval never elapses on it.
    var clock = new FakeTimeProvider();
    await using var central = await CentralHost.StartAsync(services => services.AddSingleton<TimeProvider>(clock));
    var erasures = new ServiceErasures();
    var (orders, _) = await central.EnrollServiceAsync("orders", more: services => {
      services.AddSingleton<TimeProvider>(clock);
      erasures.Register(services);
    });
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY],
      more: services => services.AddSingleton<TimeProvider>(clock));
    var store = orders.GetRequiredService<ISubjectKeyStore>();
    var personal = new SubjectKeyRef(_subject, "PersonalData");
    await store.GetOrCreateManyAsync([personal]);
    var follower = orders.GetRequiredService<SubjectErasureFollower>();
    var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.Polled += _ => firstPoll.TrySetResult();

    await follower.StartAsync(CancellationToken.None);
    await firstPoll.Task;
    await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAsync(_subject, "PersonalData");
    // The service's next key call, about anything, brings the head with it.
    await store.GetManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), "Financial")]);
    var cascaded = await erasures.CascadedAsync(1);
    await follower.StopAsync(CancellationToken.None);

    await Assert.That(cascaded.Removed).IsEquivalentTo([personal]);
    await Assert.That(erasures.Cursor).IsEqualTo(1L);
    await Assert.That(clock.GetUtcNow()).IsEqualTo(new FakeTimeProvider().GetUtcNow()).Because("no time passed");
  }
}
