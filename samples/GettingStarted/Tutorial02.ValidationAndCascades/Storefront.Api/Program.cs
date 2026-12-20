// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Checkout;
using Storefront.Api.Contracts;
using Storefront.Api.Generated;
using Whizbang.Core;
using Whizbang.Core.Observability;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddSingleton<IServiceInstanceProvider>(
  new ServiceInstanceProvider(configuration: builder.Configuration));
builder.Services.AddSingleton<CartCheckoutLog>();
builder.Services.AddReceptors();
builder.Services.AddWhizbangDispatcher();

var app = builder.Build();

app.MapPost("/cart/submit", (RequestDelegate)(async http => {
  var request = await http.Request.ReadFromJsonAsync(
    StorefrontJsonContext.Default.SubmitCartCommand,
    http.RequestAborted);
  if (request is null) {
    http.Response.StatusCode = StatusCodes.Status400BadRequest;
    return;
  }

  var dispatcher = http.RequestServices.GetRequiredService<IDispatcher>();
  try {
    var (receipt, _) = await dispatcher.LocalInvokeAsync<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)>(request);
    await http.Response.WriteAsJsonAsync(
      receipt,
      StorefrontJsonContext.Default.CartAcceptedReceipt,
      cancellationToken: http.RequestAborted);
  } catch (CommandRefusedException refused) {
    http.Response.StatusCode = StatusCodes.Status400BadRequest;
    await http.Response.WriteAsJsonAsync(
      new CartRefusedResponse(refused.Code, refused.Reason),
      StorefrontJsonContext.Default.CartRefusedResponse,
      cancellationToken: http.RequestAborted);
  }
}));

await app.RunAsync();
