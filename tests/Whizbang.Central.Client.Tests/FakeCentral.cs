// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Whizbang.Central.Client;

namespace Whizbang.Central.Client.Tests;

/// <summary>The central service as the client sees it: an in-memory handler answering each route as the test says.</summary>
internal sealed class FakeCentral : HttpMessageHandler {
  private readonly Dictionary<string, Queue<Func<HttpRequestMessage, string?, HttpResponseMessage>>> _answers = new(StringComparer.Ordinal);

  internal List<(string Path, string? Authorization, string Body, Version Version, string Query, HttpMethod Method)> Requests { get; } = [];

  internal static readonly Uri Address = new("https://central.test");

  /// <summary>When set, every request waits for it before it is answered.</summary>
  internal TaskCompletionSource? Gate { get; set; }

  /// <summary>Answers the next request to <paramref name="path"/>; the last answer repeats.</summary>
  internal FakeCentral On(string path, Func<HttpRequestMessage, string?, HttpResponseMessage> answer) {
    if (!_answers.TryGetValue(path, out var queue)) {
      _answers[path] = queue = new Queue<Func<HttpRequestMessage, string?, HttpResponseMessage>>();
    }
    queue.Enqueue(answer);
    return this;
  }

  internal FakeCentral OnJson(string path, string json, HttpStatusCode status = HttpStatusCode.OK) =>
    On(path, (_, _) => Json(json, status));

  internal FakeCentral OnToken(string token = "access-1", int expiresIn = 900) =>
    OnJson(CentralRoutes.TOKEN, $$"""{"accessToken":"{{token}}","expiresIn":{{expiresIn}},"tokenType":"Bearer"}""");

  internal static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
    new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

  internal JsonElement Body(int index) => JsonElement.Parse(Requests[index].Body);

  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    var path = request.RequestUri!.AbsolutePath;
    var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
    Requests.Add((path, request.Headers.Authorization?.ToString(), body, request.Version, request.RequestUri!.Query, request.Method));
    if (Gate is { } gate) {
      await gate.Task;
    }
    if (!_answers.TryGetValue(path, out var queue) || queue.Count == 0) {
      return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
    var answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
    return answer(request, request.Headers.Authorization?.Parameter);
  }
}

/// <summary>Hands out clients over one handler, at the central service's address, as the registration configures them.</summary>
internal sealed class FakeHttpClients(HttpMessageHandler handler) : IHttpClientFactory {
  public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = FakeCentral.Address };
}

/// <summary>A token source that counts what it was asked for.</summary>
internal sealed class CountingTokens : ICentralTokenSource {
  internal List<bool> Calls { get; } = [];

  public ValueTask<string> GetAccessTokenAsync(bool refresh = false, CancellationToken cancellationToken = default) {
    Calls.Add(refresh);
    return ValueTask.FromResult(refresh ? $"refreshed-{Calls.Count}" : "cached");
  }
}

/// <summary>A cloud identity that hands out one token and records the scopes asked for.</summary>
internal sealed class FakeTokenCredential(string token) : TokenCredential {
  internal List<string[]> Scopes { get; } = [];

  public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) {
    Scopes.Add(requestContext.Scopes);
    return new AccessToken(token, DateTimeOffset.MaxValue);
  }

  public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
    ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}
