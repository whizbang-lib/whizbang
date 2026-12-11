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
    using var request = new HttpRequestMessage(HttpMethod.Post, path) {
      Version = HttpVersion.Version20,
      VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
      Content = JsonContent.Create(body, requestInfo),
    };
    if (accessToken is not null) {
      request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }
    return await SendAsync(client, request, responseInfo, cancellationToken).ConfigureAwait(false);
  }

  internal static async Task<CentralReply<TResponse>> GetAsync<TResponse>(
      HttpClient client, string pathAndQuery, JsonTypeInfo<TResponse> responseInfo, string? accessToken, CancellationToken cancellationToken)
      where TResponse : class {
    using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery) {
      Version = HttpVersion.Version20,
      VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };
    if (accessToken is not null) {
      request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }
    return await SendAsync(client, request, responseInfo, cancellationToken).ConfigureAwait(false);
  }

  internal static async Task<CentralReply<TResponse>> SendAsync<TResponse>(
      HttpClient client, HttpRequestMessage request, JsonTypeInfo<TResponse> responseInfo, CancellationToken cancellationToken)
      where TResponse : class {
    var target = $"{client.BaseAddress}{request.RequestUri}";
    try {
      using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode) {
        var value = await response.Content.ReadFromJsonAsync(responseInfo, cancellationToken).ConfigureAwait(false)
          ?? throw new CentralServiceUnavailableException($"The central service at {target} answered {(int)response.StatusCode} with no body.");
        return new CentralReply<TResponse>(response.StatusCode, value, null);
      }
      if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests) {
        throw new CentralServiceUnavailableException(
          $"The central service at {target} did not answer: {(int)response.StatusCode} {response.ReasonPhrase} "
          + $"{await _errorMessageAsync(response, cancellationToken).ConfigureAwait(false)}".TrimEnd());
      }
      return new CentralReply<TResponse>(response.StatusCode, null, await _errorAsync(response, cancellationToken).ConfigureAwait(false));
    } catch (HttpRequestException ex) {
      throw new CentralServiceUnavailableException($"The central service at {target} could not be reached: {ex.Message}", ex);
    } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
      throw new CentralServiceUnavailableException($"The central service at {target} did not answer in time.", ex);
    } catch (JsonException ex) {
      throw new CentralServiceUnavailableException($"The central service at {target} answered with a body that is not its protocol: {ex.Message}", ex);
    }
  }

  private static async Task<ErrorResponse?> _errorAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
    var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    try {
      return text.Length == 0 ? null : JsonSerializer.Deserialize(text, CentralJsonContext.Default.ErrorResponse);
    } catch (JsonException) {
      // Not the central service's refusal (a proxy's page, for example): the status alone says what happened.
      return null;
    }
  }

  private static async Task<string> _errorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
    (await _errorAsync(response, cancellationToken).ConfigureAwait(false))?.Message ?? string.Empty;
}
