// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Contracts;
using Whizbang.Core;

var builder = WebApplication.CreateBuilder(args);

// Turnkey registration: discovers host identity, source-generated receptors, and IDispatcher.
_ = builder.Services.AddWhizbang();

var app = builder.Build();

app.MapPost("/cart/discount", async (ApplyDiscount request, IDispatcher dispatcher) => {
  var updated = await dispatcher.LocalInvokeAsync<ApplyDiscount, DiscountApplied>(request);
  return Results.Ok(updated);
});

await app.RunAsync();
