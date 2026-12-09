// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Whizbang.Central.Client;

/// <summary>What the central service answered: its status and either the response or its refusal.</summary>
internal readonly record struct CentralReply<T>(HttpStatusCode Status, T? Value, ErrorResponse? Error) where T : class {
  internal string Refusal => Error?.Message ?? $"the central service answered {(int)Status} {Status}";
}

/// <summary>
/// One request to the central service over HTTP/2 (falling back to HTTP/1.1 where the connection cannot do HTTP/2), with
/// the one rule the client lives by (#2852): only an answer is an answer. No connection, a timeout, a server error or a
/// body that does not parse is <see cref="CentralServiceUnavailableException"/>, never an empty result.
/// </summary>
internal static class CentralHttp {
  internal static async Task<CentralReply<TResponse>> PostAsync<TRequest, TResponse>(
      HttpClient client, string path, TRequest body, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo,
      string? accessToken, CancellationToken cancellationToken) where TResponse : class {
    throw new NotImplementedException();
  }

  internal static async Task<CentralReply<TResponse>> SendAsync<TResponse>(
      HttpClient client, HttpRequestMessage request, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken)
      where TResponse : class {
    throw new NotImplementedException();
  }

  private static async Task<ErrorResponse?> _errorAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private static async Task<string> _errorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
    (await _errorAsync(response, cancellationToken).ConfigureAwait(false))?.Message ?? string.Empty;
}
