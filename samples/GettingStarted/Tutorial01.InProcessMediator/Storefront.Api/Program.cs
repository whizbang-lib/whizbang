// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

var builder = WebApplication.CreateSlimBuilder(args);

// Turnkey registration: discovers host identity, source-generated receptors, and IDispatcher.
_ = builder.Services.AddWhizbang();

var app = builder.Build();

// 3. Minimal API RequestDelegate depends solely on IDispatcher and AOT JSON contexts.
app.MapPost("/cart/discount", (RequestDelegate)(async http => {
  var request = await http.Request.ReadFromJsonAsync(
    StorefrontJsonContext.Default.ApplyDiscount,
    http.RequestAborted);
  if (request is null) {
    http.Response.StatusCode = StatusCodes.Status400BadRequest;
    return;
  }

  var dispatcher = http.RequestServices.GetRequiredService<IDispatcher>();
  var updated = await dispatcher.LocalInvokeAsync<ApplyDiscount, DiscountApplied>(request);
  await http.Response.WriteAsJsonAsync(
    updated,
    StorefrontJsonContext.Default.DiscountApplied,
    cancellationToken: http.RequestAborted);
}));

await app.RunAsync();
