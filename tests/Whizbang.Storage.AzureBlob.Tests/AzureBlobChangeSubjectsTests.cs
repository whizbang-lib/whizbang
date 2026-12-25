// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: the blob a storage event names, from its subject (<c>/blobServices/default/containers/{c}/blobs/{path}</c>) or from
/// a blob or Data Lake URL; anything that names no blob is nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeFeedMapping.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#the-events-each-source-reports</docs>
public class AzureBlobChangeSubjectsTests {
  [Test]
  public async Task Parse_ReadsTheContainerAndThePath_WhateverItsSlashesAsync() {
    await Assert.That(AzureBlobChangeSubjects.Parse("/blobServices/default/containers/uploads/blobs/a/b/c.txt", "acct"))
      .IsEqualTo(new StorageObjectLocation("azure-blob", "acct", "uploads", "a/b/c.txt"));
  }

  [Test]
  [Arguments(null)]
  [Arguments("/blobServices/default")]
  [Arguments("/blobServices/default/containers/uploads")]
  [Arguments("/blobServices/default/containers//blobs/a.txt")]
  [Arguments("/blobServices/default/containers/uploads/blobs/")]
  public async Task Parse_ASubjectThatNamesNoBlob_IsNothingAsync(string? subject) {
    await Assert.That(AzureBlobChangeSubjects.Parse(subject, "acct")).IsNull();
  }

  [Test]
  public async Task FromUrl_ReadsTheContainerAndTheDecodedPathAsync() {
    await Assert.That(AzureBlobChangeSubjects.FromUrl("https://acct.dfs.core.windows.net/uploads/inbox/a%20b.pdf", "acct"))
      .IsEqualTo(new StorageObjectLocation("azure-blob", "acct", "uploads", "inbox/a b.pdf"));
  }

  [Test]
  [Arguments(null)]
  [Arguments("not a url")]
  [Arguments("https://acct.blob.core.windows.net/uploads")]
  [Arguments("https://acct.blob.core.windows.net/uploads/")]
  [Arguments("https://acct.blob.core.windows.net//a.txt")]
  public async Task FromUrl_AUrlThatNamesNoBlob_IsNothingAsync(string? url) {
    await Assert.That(AzureBlobChangeSubjects.FromUrl(url, "acct")).IsNull();
  }
}
