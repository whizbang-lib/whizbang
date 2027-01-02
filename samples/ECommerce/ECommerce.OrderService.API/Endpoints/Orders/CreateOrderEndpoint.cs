// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.OrderService.API.Endpoints.Models;
using FastEndpoints;
using Whizbang.Core;

namespace ECommerce.OrderService.API.Endpoints.Orders;

/// <summary>
/// FastEndpoints endpoint for creating orders
/// </summary>
public class CreateOrderEndpoint(IDispatcher dispatcher) : Endpoint<CreateOrderRequest, CreateOrderResponse> {

  public override void Configure() {
    Post("/orders");
    AllowAnonymous();
    Summary(s => {
      s.Summary = "Create a new order";
      s.Description = "Creates a new order and dispatches it via Whizbang";
      // Ids are UUIDv7: any other version is refused when the id is created
      s.ExampleRequest = new CreateOrderRequest {
        CustomerId = "0198c2f0-5a0f-7b2d-8a0c-1e3d5f7a9b01",
        LineItems = [
          new OrderLineItemDto {
            ProductId = "0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12",
            ProductName = "Sample Product",
            Quantity = 2,
            UnitPrice = 49.99m
          }
        ]
      };
    });
  }

  public override async Task HandleAsync(CreateOrderRequest req, CancellationToken ct) {
    var orderId = OrderId.New();
    var items = req.LineItems.ConvertAll(li => new OrderLineItem {
      ProductId = ProductId.From(Guid.Parse(li.ProductId)),
      ProductName = li.ProductName,
      Quantity = li.Quantity,
      UnitPrice = li.UnitPrice
    });

    var totalAmount = items.Sum(i => i.Quantity * i.UnitPrice);

    var command = new CreateOrderCommand {
      OrderId = orderId,
      CustomerId = CustomerId.From(Guid.Parse(req.CustomerId)),
      LineItems = items,
      TotalAmount = totalAmount
    };

    // Dispatch the command locally and wait for the result
    var orderCreated = await dispatcher.LocalInvokeAsync<OrderCreatedEvent>(command);

    Response = new CreateOrderResponse {
      OrderId = orderCreated.OrderId.Value.ToString(),
      Status = "Created",
      TotalAmount = orderCreated.TotalAmount
    };
  }
}
