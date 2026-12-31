// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.ChangeFeed;
using Microsoft.Extensions.Time.Testing;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the change feed source over the SDK's own client, answered by a recorded account. The other tests replace the
/// client, so these hold what they take for granted of the pinned SDK: a feed that has published nothing after the position
/// yields no page, and a saved continuation token is taken.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeFeedSource.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-change-feed-source</docs>
public class AzureBlobChangeFeedSdkTests {
  private const string HOST = "acct1.blob.core.windows.net";
  private static readonly DateTimeOffset _now = new(2026, 12, 20, 10, 20, 0, TimeSpan.Zero);

  private static AzureBlobChangeFeedSource _source(Account account) =>
    new(new BlobChangeFeedClient(new Uri("https://" + HOST), new BlobClientOptions { Transport = new HttpClientTransport(new HttpClient(account)) }),
      AzureChangeFixtures.ACCOUNT, new AzureBlobChangeOptions(), new FakeTimeProvider(_now));

  [Test]
  public async Task AStart_AfterTheLastPublishedHour_KeepsItsPosition_ThoughItsSegmentIsBeingWrittenAsync() {
    using var account = new Account(lastConsumable: "2026-12-20T08:00:00.000Z", segments: ["2026/12/20/0800", "2026/12/20/1000"]);
    var source = _source(account);

    var start = await source.ReadAsync(null, 10, default);
    var after = await source.ReadAsync(start.Cursor, 10, default);

    await Assert.That(after.Changes).IsEmpty().Because("the SDK passes over a segment dated after the last published hour");
    await Assert.That(after.Cursor).IsEqualTo(start.Cursor);
    await Assert.That(account.Listed).IsTrue().Because("precondition: the SDK looked at the account's segments");
  }

  [Test]
  public async Task ASavedContinuationToken_IsTakenByTheSdkAsync() {
    using var account = new Account(lastConsumable: "2026-12-20T08:00:00.000Z", segments: ["2026/12/20/0800", "2026/12/20/1000"]);
    const string token = $$$"""
      {"CursorVersion":1,"UrlHost":"{{{HOST}}}","EndTime":null,"CurrentSegmentCursor":{"ShardCursors":[],"CurrentShardPath":null,"SegmentPath":"idx/segments/2026/12/20/0900/meta.json"}}
      """;

    var batch = await _source(account).ReadAsync(token, 10, default);

    await Assert.That(batch.Cursor).IsEqualTo(token);
    await Assert.That(account.Listed).IsTrue();
  }

  /// <summary>The storage account's answers to what the SDK asks of a change feed: whether it is there, its last published hour, and its segments.</summary>
  private sealed class Account(string lastConsumable, string[] segments) : HttpMessageHandler {
    public bool Listed { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      var query = request.RequestUri!.Query;
      if (!query.Contains("comp=list", StringComparison.Ordinal)) {
        return Task.FromResult(_answer(request, request.RequestUri.AbsolutePath.EndsWith("segments.json", StringComparison.Ordinal)
          ? $$"""{"version":0,"lastConsumable":"{{lastConsumable}}"}""" : "", "application/json"));
      }
      // The years are listed with a delimiter, the segments of one without.
      var years = query.Contains("delimiter=", StringComparison.Ordinal);
      Listed |= !years;
      var items = years
        ? "<BlobPrefix><Name>idx/segments/2026/</Name></BlobPrefix>"
        : string.Concat(segments.Select(static s => $"<Blob><Name>idx/segments/{s}/meta.json</Name><Properties><BlobType>BlockBlob</BlobType></Properties></Blob>"));
      return Task.FromResult(_answer(request, $"""
        <?xml version="1.0" encoding="utf-8"?><EnumerationResults ServiceEndpoint="https://{HOST}/" ContainerName="$blobchangefeed"><Blobs>{items}</Blobs><NextMarker /></EnumerationResults>
        """, "application/xml"));
    }

    private static HttpResponseMessage _answer(HttpRequestMessage request, string body, string type) {
      var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(body, Encoding.UTF8, type) };
      response.Headers.TryAddWithoutValidation("ETag", "\"0x1\"");
      response.Content.Headers.LastModified = _now;
      return response;
    }
  }
}
