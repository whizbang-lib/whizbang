// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Storefront.Api.Contracts;
using Storefront.Api.Generated;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;

namespace Storefront.Api.Tests;

/// <summary>
/// Verifies the Tutorial 01 e-commerce storefront quote sample using TUnit.
/// </summary>
public class QuoteTests {
  private static IDispatcher _createDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider().GetRequiredService<IDispatcher>();
  }

  [Test]
  public async Task LocalInvokeAsync_Welcome10Promo_Applies10PercentDiscountAsync() {
    var dispatcher = _createDispatcher();
    var customerId = Guid.NewGuid();

    var quote = await dispatcher.LocalInvokeAsync<QuoteCalculated>(
      new CalculateQuote(customerId, Subtotal: 100m, PromoCode: "WELCOME10"));

    await Assert.That(quote.CustomerId).IsEqualTo(customerId);
    await Assert.That(quote.Subtotal).IsEqualTo(100m);
    await Assert.That(quote.Discount).IsEqualTo(10m);
    await Assert.That(quote.Total).IsEqualTo(90m);
  }

  [Test]
  public async Task LocalInvokeAsync_LowercasePromo_IsCaseInsensitiveAsync() {
    var dispatcher = _createDispatcher();

    var quote = await dispatcher.LocalInvokeAsync<QuoteCalculated>(
      new CalculateQuote(Guid.NewGuid(), Subtotal: 100m, PromoCode: "welcome10"));

    await Assert.That(quote.Discount).IsEqualTo(10m);
    await Assert.That(quote.Total).IsEqualTo(90m);
  }

  [Test]
  public async Task LocalInvokeAsync_UnknownPromo_AppliesZeroDiscountAsync() {
    var dispatcher = _createDispatcher();

    var quote = await dispatcher.LocalInvokeAsync<QuoteCalculated>(
      new CalculateQuote(Guid.NewGuid(), Subtotal: 100m, PromoCode: "NONE"));

    await Assert.That(quote.Discount).IsEqualTo(0m);
    await Assert.That(quote.Total).IsEqualTo(100m);
  }
}
