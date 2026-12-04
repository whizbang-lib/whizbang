// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// Replacing a stored descriptor (#2792) treats only "the blob is gone" (404) and "the blob changed since it was listed"
/// (412) as a conflict for the re-wrap to report. Any other failure, such as a credential without write access, reaches
/// the caller, so an operator sees why the re-wrap stopped instead of a run of silent conflicts. Azure SDK behavior is
/// mocked: Azurite cannot be made to refuse a request this way.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/AzureBlobMessageBodyStore.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public class AzureBlobStoredDescriptorFailureTests {

  [Test]
  public async Task Replace_AFailureOtherThanGoneOrChanged_ReachesTheCallerAsync() {
    var store = new AzureBlobMessageBodyStore(
      "refusing",
      new AzureBlobOffloadOptions { ConnectionString = "UseDevelopmentStorage=true", ContainerName = "refusing" },
      new RefusingContainerClient());
    var descriptor = new MessageBodyCipherDescriptor("kv", AesGcmEnvelopeCipher.ALGORITHM, "kek-2", new byte[12], new byte[60]);

    var ex = await Assert.That(async () => await store.ReplaceCipherDescriptorAsync(new StoredMessageBody("2026/12/04/a.bin", descriptor, "\"0x1\""), descriptor))
      .Throws<RequestFailedException>()
      .Because("403 is neither a deleted nor a changed blob; reporting it as a conflict would hide a missing permission");
    await Assert.That(ex!.Status).IsEqualTo(403);
  }

  /// <summary>A container whose blobs refuse every request with 403, as an account key without write access would.</summary>
  private sealed class RefusingContainerClient : BlobContainerClient {
    public override BlobClient GetBlobClient(string blobName) => new RefusingBlobClient();
  }

  private sealed class RefusingBlobClient : BlobClient {
    public override Task<Response<BlobProperties>> GetPropertiesAsync(BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default) =>
      throw new RequestFailedException(403, "This request is not authorized to perform this operation.");
  }
}
