// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ECommerce.InventoryWorker.Services;

/// <summary>
/// Seeds the product catalog when the service starts: runs <see cref="ProductCatalogSeeder"/> once, in its own
/// scope (the seeder reads the catalog through a scoped lens). Program.cs hosts it with
/// <c>AddWhizbangWorker</c>, so it starts once the service accepts commands.
/// </summary>
public class ProductSeedService(IServiceScopeFactory scopes) : IHostedService {

  /// <inheritdoc />
  public async Task StartAsync(CancellationToken cancellationToken) {
    await using var scope = scopes.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ProductCatalogSeeder>().SeedAsync(cancellationToken);
  }

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
