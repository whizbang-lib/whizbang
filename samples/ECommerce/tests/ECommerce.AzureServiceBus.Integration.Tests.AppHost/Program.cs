// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

var builder = DistributedApplication.CreateBuilder(args);

// PostgreSQL for Whizbang (shared by both services)
// Use Session lifetime for tests to get clean state on every test run
_ = builder.AddPostgres("postgres")
  .WithLifetime(ContainerLifetime.Session)
  .AddDatabase("whizbang-integration-test");

// NOTE: Azure Service Bus Emulator is NOT managed by Aspire
// Aspire's built-in emulator orchestration causes OOM crashes on ARM64 (Mac M-series) when
// provisioning topics via Config.json or dynamic topic creation.
//
// Instead, the tests start the emulator directly via docker compose (ServiceBusEmulatorHost in Whizbang.Testing)
// with a pre-configured Config-Named.json.
//
// This approach provides:
// - Stable emulator operation without OOM crashes
// - Proper Config.json format with all required properties
// - Direct docker-compose control without Aspire interference
//
// See: Fixtures/ServiceBusBatchFixture.cs and Config-Named.json in ECommerce.AzureServiceBus.Integration.Tests

// Export connection strings for tests to consume
await builder.Build().RunAsync();
