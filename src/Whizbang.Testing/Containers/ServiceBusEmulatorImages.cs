// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>
/// The images the Azure Service Bus emulator fixtures start alongside the emulator.
/// </summary>
/// <remarks>
/// <para>
/// The emulator keeps its state in a SQL Server it reaches by the <c>SQL_SERVER</c> host name. The sidecar
/// is Microsoft's Azure SQL Database container, which is published for linux/arm64 and linux/amd64, so the
/// emulator runs natively on Apple Silicon and ARM build hosts as well as on x86 CI; the
/// <c>mcr.microsoft.com/mssql/server</c> images are Intel-only and run under emulation on ARM.
/// </para>
/// <para>
/// The image publishes only a <c>latest</c> tag, so it is pinned by the digest of its multi-arch index. MCR is
/// not rate limited and is not mirrored (<see cref="CiImages"/> covers Docker Hub images only), so the
/// reference is pulled as written. <c>samples/ECommerce/tests/ECommerce.AzureServiceBus.Integration.Tests/docker-compose.servicebus.yml</c>
/// repeats it for manual runs.
/// </para>
/// </remarks>
public static class ServiceBusEmulatorImages {
#pragma warning disable CA1707 // project convention: public const strings use UPPER_CASE with underscores
  /// <summary>
  /// The SQL sidecar: the multi-arch Azure SQL Database container, pinned by index digest. Takes
  /// <c>ACCEPT_EULA=Y</c> and <c>MSSQL_SA_PASSWORD</c> and listens on 1433; its sqlcmd is
  /// <c>/opt/mssql-tools18/bin/sqlcmd</c> and needs <c>-C</c>.
  /// </summary>
  public const string SQL_SERVER =
    "mcr.microsoft.com/mssql/azure-sql-db-server@sha256:8323f47dad34124f391413c3c3182ca89da5632888df6cfb5326574026599c57";

  /// <summary>
  /// The Azure Service Bus emulator. Microsoft publishes it under <c>latest</c>. CI pulls it, with the
  /// <see cref="SQL_SERVER"/> sidecar, before the Service Bus suites run, reading both names from this file
  /// (<c>.github/scripts/Get-ServiceBusEmulatorImages.ps1</c>), so a slow registry never spends a fixture's startup budget.
  /// </summary>
  public const string EMULATOR = "mcr.microsoft.com/azure-messaging/servicebus-emulator:latest";
#pragma warning restore CA1707

  /// <summary>
  /// Whether a sidecar container started from <paramref name="image"/> may be reused. The image is read with
  /// <c>docker inspect</c> (its <c>.Config.Image</c>). The fixtures keep their containers running between
  /// runs, so one started from any other image is recreated rather than reused.
  /// </summary>
  /// <param name="image">The container's image reference; null when it could not be read.</param>
  /// <returns>True only for <see cref="SQL_SERVER"/>.</returns>
  public static bool IsCurrentSqlServer(string? image) =>
    string.Equals(image?.Trim(), SQL_SERVER, StringComparison.Ordinal);
}
