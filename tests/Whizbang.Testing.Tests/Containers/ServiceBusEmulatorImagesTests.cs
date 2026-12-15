// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// Locks the SQL sidecar the Azure Service Bus emulator fixtures start: Microsoft's multi-arch Azure SQL
/// Database container (linux/arm64 + linux/amd64), pinned by index digest, so the emulator runs natively on
/// Apple Silicon and ARM build hosts as well as x86 CI, and the image cannot move under the tests.
/// </summary>
public class ServiceBusEmulatorImagesTests {
  private const string MIRROR = "ghcr.io/whizbang-lib/ci-mirror/";

  [Test]
  public async Task SqlServer_IsTheDigestPinnedMultiArchAzureSqlDatabaseImageAsync() {
    await Assert.That(ServiceBusEmulatorImages.SQL_SERVER).IsEqualTo(
      "mcr.microsoft.com/mssql/azure-sql-db-server@sha256:8323f47dad34124f391413c3c3182ca89da5632888df6cfb5326574026599c57");
  }

  [Test]
  public async Task SqlServer_IsNotTheIntelOnlySqlServerImageAsync() {
    await Assert.That(ServiceBusEmulatorImages.SQL_SERVER).DoesNotStartWith("mcr.microsoft.com/mssql/server");
  }

  [Test]
  public async Task SqlServer_IsNeverRoutedThroughTheDockerHubMirrorAsync() {
    // MCR is not rate limited and is not mirrored (.github/ci-images.txt lists Docker Hub images only), so
    // the digest-pinned reference must reach docker unchanged even when CI sets the mirror prefix.
    await Assert.That(CiImages.HasRegistry(ServiceBusEmulatorImages.SQL_SERVER)).IsTrue();
    await Assert.That(CiImages.Resolve(ServiceBusEmulatorImages.SQL_SERVER, MIRROR)).IsEqualTo(ServiceBusEmulatorImages.SQL_SERVER);
  }
  [Test]
  public async Task Emulator_IsMicrosoftsServiceBusEmulatorFromMcrAsync() {
    await Assert.That(ServiceBusEmulatorImages.EMULATOR).IsEqualTo("mcr.microsoft.com/azure-messaging/servicebus-emulator:latest");
  }

  [Test]
  public async Task Emulator_IsNeverRoutedThroughTheDockerHubMirrorAsync() {
    await Assert.That(CiImages.Resolve(ServiceBusEmulatorImages.EMULATOR, MIRROR)).IsEqualTo(ServiceBusEmulatorImages.EMULATOR);
  }

  [Test]
  public async Task IsCurrentSqlServer_ContainerFromThePinnedImage_IsReusableAsync() {
    await Assert.That(ServiceBusEmulatorImages.IsCurrentSqlServer(ServiceBusEmulatorImages.SQL_SERVER)).IsTrue();
  }

  [Test]
  public async Task IsCurrentSqlServer_IgnoresTheNewlineDockerInspectPrintsAsync() {
    await Assert.That(ServiceBusEmulatorImages.IsCurrentSqlServer($" {ServiceBusEmulatorImages.SQL_SERVER}\n")).IsTrue();
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  [Arguments("mcr.microsoft.com/mssql/server:2022-latest")]
  [Arguments("mcr.microsoft.com/mssql/azure-sql-db-server:latest")]
  [Arguments("mcr.microsoft.com/mssql/azure-sql-db-server@sha256:0000000000000000000000000000000000000000000000000000000000000000")]
  public async Task IsCurrentSqlServer_ContainerFromAnyOtherImage_MustBeRecreatedAsync(string? image) {
    // A container left running by an earlier run (the fixtures keep them for reuse) from the old Intel-only
    // image, or from an older pin, must not be reused, or the switch never reaches that machine.
    await Assert.That(ServiceBusEmulatorImages.IsCurrentSqlServer(image)).IsFalse();
  }
}
