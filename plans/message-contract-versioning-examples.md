# Message contract versioning by example

Companion to [message-versioning-and-duck-typing.md](message-versioning-and-duck-typing.md). It shows what a developer writes for each kind of change.

**Status key:** **Today** works in the current release. **Fixed here** is fixed on this branch. **Designed** is decided but not built. **Proposed** still needs a decision on the names or shape shown.

## Which approach to use

| The change | Use | Example |
|---|---|---|
| Add a field | `[InVersions(From = n)]` | 2 |
| Remove a field | `[InVersions(Through = n)]` | 3 |
| Rename a field | `[InVersions(..., Name = "Old")]` | 4 |
| Change a field's type | Retire the old field, add a new one | 5 |
| Several changes at once | One new version for all of them | 6 |
| A different shape altogether | A new class with `[SchemaVersion]` | 7 |
| Same shape, new meaning | A new class with `[SchemaVersion]` | 8 |
| Rename or move the class | `[PinnedId]`, no new version | 9 |
| Another service's message, without its assembly | `[RepresentsMessage]` | 11 |

Rule of thumb: one class for changes a reader can follow field by field, a new class when old and new need different code.

## 1. The first version

**Today**, except for the lock command, which is **designed**.

```csharp
namespace Domain.Events;

[PinnedId("6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10")]
public sealed record CartCreated : IEvent {
  [StreamId] public required Guid CartId { get; init; }
  public required string CustomerName { get; init; }
  public decimal Total { get; init; }
}
```

No version attribute means version 1, and version 1 needs no reason. Record it once:

```bash
whizbang contracts lock --new
# or, with nothing to install:
dotnet build -p:WhizbangLockContracts=new
```

That writes `.whizbang/contracts/Domain.Events.CartCreated/v1.json`. Commit it.

To choose a name that never depends on the class, give the message one:

```csharp
[SchemaVersion("cart-created", 1)]
public sealed record CartCreated : IEvent { /* ... */ }
```

Choose it before the first release. It can't change afterwards.

## 2. Add a field

**Designed.**

```csharp
[InVersions(From = 2, Reason = "Promotions need to know which coupon was used")]
public string? CouponCode { get; init; }
```

The class is now at version 2. An added field must be nullable or have a default, because version 1 messages don't have it:

```csharp
[InVersions(From = 2, Reason = "Marketing consent is now recorded per cart")]
public bool AcceptsMarketing { get; init; } = false;
```

Choose the default with care. Every old event replays with it, so changing it later is a new version too.

## 3. Remove a field

**Designed.** Keep the property, and say which version was the last to use it.

```csharp
[InVersions(Through = 2, Reason = "Totals are calculated by Pricing")]
public decimal Total { get; init; }
```

This makes version 3, the first without it. Old events still have the value, so the property stays readable. Senders keep writing it until no running service needs it.

## 4. Rename a field

**Designed.**

```csharp
[InVersions(From = 1, Through = 3, Name = "CustomerName", Reason = "A buyer may not be a customer yet")]
public required string BuyerName { get; init; }
```

Versions 1 to 3 read and write `CustomerName`. Version 4 onwards uses `BuyerName`. Repeat the attribute if it is renamed again.

### Inside a type several messages carry

A type like `Address` has no versions of its own. Mark the member with the name it had, and give every message that carries the type a new version. The build lists them.

```csharp
public sealed record Address {
  [FormerName("Street")]
  public required string FirstLine { get; init; }
}

[SchemaVersion(2, Reason = "Addresses can have several lines")]
public sealed record CustomerMoved([property: StreamId] Guid CustomerId, Address To) : IEvent;
```

Older messages still hold `Street`, and it is read into `FirstLine`. Keep the mark for as long as such messages exist: taking it off is a change too, and the build says so.

## 5. Change a field's type

**Designed**, using an upcaster. Don't change the type in place. Retire one field and add another:

```csharp
[InVersions(Through = 4, Reason = "Carts can hold more than one currency")]
public decimal Total { get; init; }

[InVersions(From = 5, Reason = "Carts can hold more than one currency")]
public Money? TotalAmount { get; init; }
```

If old events need a value for the new field, fill it in as they are read:

```csharp
public sealed class CartTotalUpcaster : IEventUpcaster {
  public bool CanUpcast(IEvent e) => e is CartCreated { TotalAmount: null };

  public IEvent Upcast(IEvent e) {
    var cart = (CartCreated)e;
    return cart with { TotalAmount = new Money(cart.Total, "USD") };
  }
}

services.AddEventUpcaster<CartTotalUpcaster>();
```

An upcaster must be pure: no clock, database, network or randomness.

## 6. Several changes at once

**Designed.** Changes made together share one version, across as many messages as you like.

```csharp
[InVersions(From = 6, Reason = "Gift carts")]
public bool IsGift { get; init; }

[InVersions(From = 6, Reason = "Gift carts")]
public string? GiftMessage { get; init; }
```

`whizbang contracts lock --new` writes one new file for each message that changed.

## 7. A new class for a new version

**Designed.** Use this when the shape is too different to describe field by field. C# needs a new class name, so the attribute says what it is a version of.

```csharp
// By type: safe when the original class is renamed.
[SchemaVersion(typeof(CartCreated), 7, Reason = "A cart can now have several buyers")]
public sealed record CartCreatedV7 : IEvent {
  [StreamId] public required Guid CartId { get; init; }
  public required IReadOnlyList<Buyer> Buyers { get; init; }
}

// By name: for when the original class isn't available here.
[SchemaVersion("Domain.Events.CartCreated", 7, Reason = "A cart can now have several buyers")]
```

The name is the one in the message contract lock, which is the class's full name when it was first locked. Two classes can't claim the same version.

### Who receives it

Each handler gets exactly the type it asks for:

```csharp
public sealed class SendWelcome : IReceptor<CartCreated> { /* CartCreated only */ }
public sealed class NotifyBuyers : IReceptor<CartCreatedV7> { /* CartCreatedV7 only */ }
```

An upcaster changes that by turning old events into new ones:

```csharp
public sealed class CartCreatedToV7 : IEventUpcaster {
  public IReadOnlyList<Type> SourceTypes => [typeof(CartCreated)];
  public IReadOnlyList<Type> TargetTypes => [typeof(CartCreatedV7)];

  public bool CanUpcast(IEvent e) => e is CartCreated;

  public IEvent Upcast(IEvent e) {
    var cart = (CartCreated)e;
    return new CartCreatedV7 { CartId = cart.CartId, Buyers = [new Buyer(cart.BuyerName)] };
  }

  // Does this handler still get the original? Without this, no handler of the original runs.
  public bool AlsoDeliverOriginalTo(Type handler) => handler == typeof(SendWelcome);
}
```

- **Received messages** go through upcasters before any handler runs, and stored events before a perspective applies them. The database queues an old event for every perspective that applies what it becomes, so a live read model and a rebuilt one are the same. A message sent in memory is never converted.
- **Declare the types.** `SourceTypes` and `TargetTypes` are what the service subscribes to and reads, so a type left out never arrives. Steps add up: with v1 to v2 and v2 to v3 registered, a perspective of v3 gets v1 events too.
- **The version is there to ask for.** When one class holds several versions, override `CanUpcast(IEvent storedEvent, MessageContractStamp? contract)`. Null means the version isn't known. It never means version 1.
- **Perspectives** only ever see the final event, so nothing is counted twice. After adding this upcaster a perspective must apply `CartCreatedV7`. One that applies only `CartCreated` stops the service at startup, because it would receive nothing. It may apply both: an event the upcaster declines stays what it was.
- **Commands** have `ICommandUpcaster`, with the same members, registered with `services.AddCommandUpcaster<T>()`. The service also listens on the inbox of the old command's namespace.

## 8. Same shape, new meaning

**Designed.** No tool can see this change, so you have to declare it.

```csharp
[SchemaVersion(typeof(PriceQuoted), 2, Reason = "Price now includes tax")]
public sealed record PriceQuotedV2 : IEvent {
  [StreamId] public required Guid QuoteId { get; init; }
  public required decimal Price { get; init; }
}
```

A new class is safest here. With one class, handlers couldn't tell which meaning they were given.

## 9. Rename or move the class

`[PinnedId]` and the ledger exist **today**. This is not a new version, because the message has not changed.

```csharp
[PinnedId("6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10")] // unchanged
public sealed record BasketCreated : IEvent { /* same fields */ }
```

**Today** you record the old name by hand in `.whizbang/pinned-type-ledger.json`:

```json
{
  "pinnedId": "6f0c1a52-8a57-4f0e-9d0c-2b8a4c1f7e10",
  "clrTypeName": "Domain.Events.BasketCreated",
  "kind": "event",
  "formerNames": ["Domain.Events.CartCreated"]
}
```

> **Avoid deploying event renames until this branch ships.** In the current release, events stored under the old name are skipped when read, and updates still waiting for them are deleted at startup. **Fixed here.**

## 10. Update a version you haven't released

**Designed.** You locked version 2, then changed your mind before merging it:

```bash
whizbang contracts lock --update   # rewrite v2
whizbang contracts lock --new      # keep v2 and add v3
```

Once version 2 is on the shared branch, `--update` is refused and only `--new` works.

If two branches both add version 3 of one message, Git reports a conflict. Keep the version 3 that merged first, change your attributes to version 4, and lock again.

## 11. Read another service's message as your own type

**Designed.** For a service that doesn't reference the sender's assembly.

```csharp
[RepresentsMessage("Domain.Events.CartCreated, Domain.Contracts", Version = 2)]
public sealed record CartForShipping : IEvent {
  [StreamId] public required Guid CartId { get; init; }
  public string? CouponCode { get; init; }
}
```

- Name the message as it is sent: its full type name and its assembly. Without the assembly the build refuses it, because subscriptions and stored events are matched by the whole name. If the sender moved it to another assembly, repeat the attribute with each name.
- Declare only the fields you need. Extra fields are ignored.
- A message without one of your required fields is refused, and the refusal is logged and counted.
- If the service also has the real `CartCreated`, the real type wins, and the build warns that yours is never read.
- Leave `Version` out to read any version your type can.
- To have the build check your type, keep a copy of the sender's lock in `.whizbang/represented/Domain.Events.CartCreated/v2.json`, or point at the sender's own file:

```xml
<WhizbangRepresentedContracts Include="../Sales/.whizbang/contracts/*/v*.json" />
```
- What is stored is always the sender's original name and payload.

## What the lock file looks like

**Proposed** format. Generated, committed, and never edited by hand.

```json
{
  "message": "Domain.Events.CartCreated",
  "version": 2,
  "kind": "event",
  "reasons": ["Promotions need to know which coupon was used"],
  "fields": [
    { "name": "CartId", "type": "guid", "required": true, "streamId": true },
    { "name": "CustomerName", "type": "string", "required": true },
    { "name": "Total", "type": "decimal", "default": "0" },
    { "name": "CouponCode", "type": "string", "nullable": true }
  ]
}
```

## What the build tells you

**Proposed** wording, **designed** behavior.

| You did | The build says |
|---|---|
| Changed a released message without a version | `CartCreated` changed since version 2: added `CouponCode`. Mark the change with `[InVersions(From = 3, Reason = "...")]`, then run `whizbang contracts lock --new`, or `dotnet build -p:WhizbangLockContracts=new`. |
| Added the attribute but did not lock | `CartCreated` version 3 is not locked. Run `whizbang contracts lock --new`, or `dotnet build -p:WhizbangLockContracts=new`. |
| Left out the reason | `CartCreated.CouponCode` needs a `Reason` for version 3. |
| Edited a released version | CI: `CartCreated` version 2 is released and can't change. Restore the file and add a new version. |

## Between services on different versions

**Designed**, unless the row says otherwise. This is the goal, not how it behaves now.

| The sender | An older reader |
|---|---|
| Added a field | Ignores it, and keeps it in what it stores (PR #3390, not merged yet) |
| Removed or renamed a field | Still gets the old field until no running service needs it |
| Sent a new class | Reads it as the newest version it has, if compatible |
| Sent something it can't read | Holds the message and raises an alert. Never dropped |

## Delete an event, and bring it back

Events stay stored after their class is gone, so the build asks for the class back unless you record why it went.

```shell
whizbang contracts remove CartAbandoned --reason "Carts no longer expire"
```

Delete the class and commit `removed.json` with it. The locks stay. To undo it, or to read an old version in an upcaster:

```shell
whizbang contracts restore CartAbandoned
whizbang contracts restore CartCreated --version 1
```

The first writes the class from its lock and takes the record away. The second writes `CartCreatedV1` beside the current one. Neither writes over a file. The JSON is exactly as it was locked. Methods and comments are not in a lock, and lists and ids come back as plain types.

## Locks that come with a library

Nothing to do: a library's package carries its locks, and a project reference leads to them. A type of yours that stands for one of its messages (`[RepresentsMessage]`) is checked against them in your build. They are never taken for your own.
