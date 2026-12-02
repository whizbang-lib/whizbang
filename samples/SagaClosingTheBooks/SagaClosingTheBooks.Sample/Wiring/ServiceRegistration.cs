// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using SagaClosingTheBooks.Contracts.Sagas;
using SagaClosingTheBooks.Sample.Operations;

namespace SagaClosingTheBooks.Sample.Wiring;

/// <summary>The DI wiring a consuming service performs for the sample saga.</summary>
/// <remarks>
/// The generated <c>AddImportCatalogSaga()</c> registers the saga's service and, when the container does not have it
/// yet, the saga infrastructure: options bound from <c>Whizbang:Sagas</c>, the routers for watchdog ticks, abandon
/// deadlines and cancels, and the maintenance steps. Nothing else is needed for cancel, abandonment or closing.
/// </remarks>
public static class ServiceRegistration {
  /// <summary>Registers the catalog import saga and the operations over it.</summary>
  public static IServiceCollection AddSagaClosingTheBooksSample(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);

    services.AddImportCatalogSaga();
    services.AddScoped<CatalogImportOperations>();

    return services;
  }
}
