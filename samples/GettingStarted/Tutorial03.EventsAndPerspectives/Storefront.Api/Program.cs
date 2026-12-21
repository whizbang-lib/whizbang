// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Storefront.Api.Contracts;
using Storefront.Api.Data;
using Storefront.Api.Generated;
using Storefront.Api.Perspectives;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Observability;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.EFCore.Postgres.Generated;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddSingleton<IServiceInstanceProvider>(
  new ServiceInstanceProvider(configuration: builder.Configuration));
builder.Services.AddSingleton(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
builder.Services.AddDbContextFactory<StorefrontDbContext>(options =>
  options.UseInMemoryDatabase("StorefrontReadModels")
    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
builder.Services.AddScoped(sp =>
  sp.GetRequiredService<IDbContextFactory<StorefrontDbContext>>().CreateDbContext());

builder.Services.AddReceptors();
builder.Services.AddWhizbangDispatcher();
builder.Services.Configure<Whizbang.Core.Configuration.WhizbangCoreOptions>(options =>
  options.DefaultQueryScope = QueryScope.Global);
_ = builder.Services
  .AddWhizbang()
  .WithEFCore<StorefrontDbContext>()
  .WithDriver.InMemory;
builder.Services.AddSingleton<Whizbang.Core.Messaging.IEventStore>(_ =>
  new Whizbang.Core.Messaging.InMemoryEventStore());

var app = builder.Build();

app.MapPost("/orders", (RequestDelegate)(async http => {
  var cmd = await http.Request.ReadFromJsonAsync(StorefrontJsonContext.Default.PlaceOrderCommand, http.RequestAborted);
  if (cmd is null) { http.Response.StatusCode = 400; return; }
  var dispatcher = http.RequestServices.GetRequiredService<IDispatcher>();
  var (receipt, _) = await dispatcher.LocalInvokeAsync<PlaceOrderCommand, (OrderReceipt, OrderPlacedEvent)>(cmd);
  await http.Response.WriteAsJsonAsync(receipt, StorefrontJsonContext.Default.OrderReceipt, cancellationToken: http.RequestAborted);
}));

app.MapGet("/orders/{orderId:guid}", (RequestDelegate)(async http => {
  if (!Guid.TryParse(http.Request.RouteValues["orderId"]?.ToString(), out var orderId)) {
    http.Response.StatusCode = 400;
    return;
  }

  var query = http.RequestServices.GetRequiredService<ILensQuery<OrderSummaryView>>();
  var view = await query.DefaultScope.GetByIdAsync(orderId, http.RequestAborted);
  if (view is null) { http.Response.StatusCode = 404; return; }
  await http.Response.WriteAsJsonAsync(view, StorefrontJsonContext.Default.OrderSummaryView, cancellationToken: http.RequestAborted);
}));

await app.RunAsync();
