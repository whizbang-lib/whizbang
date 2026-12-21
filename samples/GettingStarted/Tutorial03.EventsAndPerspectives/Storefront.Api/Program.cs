// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Storefront.Api.Contracts;
using Storefront.Api.Data;
using Storefront.Api.Perspectives;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<StorefrontDbContext>(options =>
  options.UseInMemoryDatabase("StorefrontReadModels")
    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

_ = builder.Services
  .AddWhizbang()
  .WithEFCore<StorefrontDbContext>()
  .WithDriver.InMemory;

var app = builder.Build();

app.MapPost("/orders", async (PlaceOrderCommand cmd, IDispatcher dispatcher) => {
  var (receipt, _) = await dispatcher.LocalInvokeAsync<PlaceOrderCommand, (OrderReceipt, OrderPlacedEvent)>(cmd);
  return Results.Ok(receipt);
});

app.MapGet("/orders/{orderId:guid}", async (Guid orderId, ILensQuery<OrderSummaryView> query, CancellationToken ct) => {
  var view = await query.Scope(QueryScope.Global).GetByIdAsync(orderId, ct);
  return view is null ? Results.NotFound() : Results.Ok(view);
});

await app.RunAsync();
