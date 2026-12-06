// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Storage.Blobs.Models;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// One more Azure Blob location the archive is written to, as a replica (#2870), bound from an entry of
/// <c>Whizbang:Storage:AzureBlob:Archive:Replicas</c>. A full location: its own account (or the archive's when it names
/// none), its container (or the archive's), its logical connection name (or the archive's). Every other setting is the
/// archive's.
/// </summary>
/// <docs>fundamentals/storage/azure-blob#archive-replicas</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobArchiveReplicaConfigurationTests.cs</tests>
public sealed class AzureBlobArchiveReplicaOptions {
  /// <summary>The replica account's Blob service endpoint, authenticated with the registered <c>TokenCredential</c>.</summary>
  public Uri? ServiceUri { get; set; }

  /// <summary>
  /// A storage connection string for the replica's account. Set this or <see cref="ServiceUri"/>, not both; neither uses
  /// the archive's account.
  /// </summary>
  public Whizbang.Core.Configuration.SensitiveString? ConnectionString { get; set; }

  /// <summary>The container that holds the replica's objects; the archive's container when <see langword="null"/>.</summary>
  public string? ContainerName { get; set; }

  /// <summary>
  /// The logical name of the replica's storage connection, recorded with its location; the archive's when
  /// <see langword="null"/>. A name, never a connection string.
  /// </summary>
  public string? ConnectionName { get; set; }

  /// <summary>
  /// Whether the replica is part of the quorum (the default): a stream's live rows are deleted only once every Required
  /// replica that is in sync holds a verified copy of its objects. An optional replica (<see langword="false"/>) is caught
  /// up by the repair step and never holds an archive up.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#the-quorum</docs>
  public bool Required { get; set; } = true;

  /// <summary>The access tier the replica's objects are written at; the archive's when <see langword="null"/>.</summary>
  public AccessTier? AccessTier { get; set; }

  /// <summary>Whether this replica names its own account.</summary>
  internal bool NamesAccount => ServiceUri is not null || !string.IsNullOrWhiteSpace(ConnectionString?.Reveal());
}
