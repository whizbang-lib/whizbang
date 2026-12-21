// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Storefront.Api.Checkout;
using Storefront.Api.Contracts;
using Whizbang.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<CartCheckoutLog>();
_ = builder.Services.AddWhizbang();

var app = builder.Build();

app.MapPost("/cart/submit", async (SubmitCartCommand request, IDispatcher dispatcher) => {
  try {
    var (receipt, _) = await dispatcher.LocalInvokeAsync<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)>(request);
    return Results.Ok(receipt);
  } catch (CommandRefusedException refused) {
    return Results.BadRequest(new CartRefusedResponse(refused.Code, refused.Reason));
  }
});

await app.RunAsync();
