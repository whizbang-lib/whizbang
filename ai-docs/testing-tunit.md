# TUnit Testing Standards

**Critical Documentation for Modern .NET Testing**

TUnit is a modern, source-generation-based testing framework that works fundamentally differently from xUnit/NUnit/MSTest. This document covers the critical differences Claude Code must understand.

---

## Table of Contents

1. [Critical TUnit CLI Differences](#critical-tunit-cli-differences)
2. [TUnit Test Patterns](#tunit-test-patterns)
3. [Rocks Mocking Library](#rocks-mocking-library)
4. [Bogus Fake Data Generation](#bogus-fake-data-generation)
5. [Property Tests with FsCheck](#property-tests-with-fscheck)
6. [Common Mistakes](#common-mistakes) (includes **Mistake 7: NEVER use Task.Delay in tests**)
7. [Which Project a Test Belongs In](#which-project-a-test-belongs-in)

---

## Which Project a Test Belongs In

Every test project declares `<WhizbangTestType>` (and `<WhizbangTestTags>`) in its `.csproj`, and the
type decides which runs select it. Put a test in a project of the right type: the `testing` skill
(`.claude/skills/testing/SKILL.md`) classifies it, and docs/TEST-PROJECTS.md has the full rules.

| Type | What the test may do | Project naming | Run it |
|------|----------------------|----------------|--------|
| `Unit` | One deterministic flow: an injected fake clock (`FakeTimeProvider`), no background threads or hosted workers, no real I/O | `<Source>.Tests` | `-Mode AiUnit` |
| `Component` | Real workers and threads in one process, no external infrastructure. Every interleaving fixed by signals; every asynchronous assertion waits on the signal for the exact transition it asserts (never a delay, a poll, or a timeout used as the wait) | `<Source>.Component.Tests` | `-Mode AiComponent` |
| `Integration` | Containers and real infrastructure, selected per suite by tag (`Postgres`, `RabbitMQ`, `AzureServiceBus`, `AzureBlob`, `InMemory`, `Integration`) | `<Source>.Integration.Tests` | `-Mode AiIntegrations -Tag <tag>` |
| `Benchmark`, `Soak` | Measurements; never part of the gate | | BenchmarkDotNet, `scripts/Run-Soak.ps1` |
| `NativeAot` | Integration tests run as a native AOT executable (`Whizbang.NativeAot.Integration.Tests`, `Whizbang.NativeAot.GraphQL.Tests`) | | `Test · Native AOT` and `Test · Native AOT GraphQL` in `.github/workflows/ci.yml` (`ai-docs/aot-requirements.md`) |

A test that starts a worker with `StartAsync`, runs `Task.Run` or a `Thread`, touches the file system or
starts a process is not a unit test. One that only sleeps or reads `TimeProvider.System` is a unit test
with a race in it: give it a fake clock rather than moving it. Moving an existing test
between projects goes through `scripts/Move-TestReference.ps1`, which relinks every `<tests>` tag and
doc reference that names it (#1264).

---

## Critical TUnit CLI Differences

### ❌ WRONG - Standard dotnet test filtering

TUnit does **NOT** use the standard `--filter` argument like other frameworks!

```bash
# ❌ DOESN'T WORK with TUnit!
dotnet test --filter "FullyQualifiedName~MyTest"
dotnet test --filter "TestCategory=Integration"
```

### ✅ CORRECT - TUnit uses `--treenode-filter`

TUnit is built on Microsoft.Testing.Platform and uses tree-based filtering:

```bash
# With dotnet run (PREFERRED)
dotnet run --treenode-filter "/{Assembly}/{Namespace}/{Class}/{Method}"
dotnet run --treenode-filter "/*/*/MyTestClass/*"
dotnet run --treenode-filter "/*/*/*/*[Category=Integration]"

# With dotnet test (requires -- before flags)
dotnet test -- --treenode-filter "/*/*/MyTestClass/*"
dotnet test -- --treenode-filter "/*/*/*/*[Category=Integration]"
```

### TreeNode Filter Syntax

**Format:** `/{AssemblyName}/{Namespace}/{ClassName}/{MethodName}`

**Wildcards:**
- `*` matches any single segment
- `**` matches any number of segments (not widely supported yet)

**Property Filters:**
- Use `[PropertyName=Value]` syntax
- Example: `/*/*/*/*[Category=Integration]`

**Examples:**

```bash
# Run all tests in a specific class
dotnet run --treenode-filter "/*/*/OrderServiceTests/*"

# Run specific test method
dotnet run --treenode-filter "/*/*/OrderServiceTests/ProcessOrder_ValidInput_ReturnsSuccessAsync"

# Run all tests with Category property
dotnet run --treenode-filter "/*/*/*/*[Category=Integration]"

# Exclusion (NOT operator)
dotnet run --treenode-filter "/*/(! *SmokeTests)/*/*"
```

---

## Coverage Collection

### ❌ WRONG - Old coverage approach

```bash
# Doesn't work with TUnit/Microsoft.Testing.Platform
dotnet test --collect:"XPlat Code Coverage"
```

### ✅ CORRECT - TUnit coverage collection

TUnit uses `dotnet run` with Microsoft.Testing.Extensions.CodeCoverage:

```bash
# Navigate to test project directory
cd tests/Whizbang.Core.Tests

# Run tests with coverage using dotnet run
dotnet run -- --coverage --coverage-output-format cobertura --coverage-output coverage.xml

# Coverage file location
# bin/Debug/net10.0/TestResults/coverage.xml
```

### Coverage Options

```bash
--coverage                              # Enable coverage collection
--coverage-output-format cobertura      # Format: cobertura, xml, or coverage (binary)
--coverage-output coverage.xml          # Output file path
```

---

## Additional TUnit CLI Flags

```bash
--timeout 30s                  # Global test timeout (format: [h|m|s])
--report-trx                   # Generate TRX test results
--minimum-expected-tests 50    # Fail if fewer tests found
--help                         # Show all available options
```

### Complete Example

```bash
# Full test run with coverage and TRX report
cd tests/Whizbang.Core.Tests
dotnet run -- \
  --coverage \
  --coverage-output-format cobertura \
  --coverage-output coverage.xml \
  --report-trx \
  --timeout 5m \
  --treenode-filter "/*/*/*/*[!Category=Slow]"
```

---

## TUnit Test Patterns

### Test Structure

```csharp
using TUnit.Assertions;
using TUnit.Core;

namespace Whizbang.Core.Tests;

public class OrderServiceTests {

    [Test]
    public async Task ProcessOrder_ValidInput_ReturnsSuccessAsync() {
        // Arrange
        var order = new Order { Id = Guid.CreateVersion7() };
        var service = new OrderService();

        // Act
        var result = await service.ProcessAsync(order);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result.Status).IsEqualTo(OrderStatus.Completed);
    }
}
```

### Critical Naming Convention

✅ **ALL async test methods MUST end with `Async` suffix:**

```csharp
// ✅ CORRECT
[Test]
public async Task ProcessOrder_ValidInput_ReturnsSuccessAsync() { }

[Test]
public async Task GetCustomer_NotFound_ThrowsExceptionAsync() { }

// ❌ WRONG - Missing Async suffix
[Test]
public async Task ProcessOrder_ValidInput_ReturnsSuccess() { }  // WRONG!
```

**Naming Pattern:** `MethodUnderTest_Scenario_ExpectedOutcomeAsync`

### A fixture tears down in one place (WHIZ609)

TUnit runs a test class's `[After(Test)]` hooks and then, when the instance is `IDisposable` or `IAsyncDisposable`,
disposes it. A fixture that is both tears down **twice**: once as the hook, again as the `Dispose` that calls it (or the
hook that is itself `DisposeAsync`). Idempotent teardown hides it; a teardown that is not (a second drop of a database
whose name another test already reuses, a second dispose of a shared data source) fails somewhere else, later.

The build rejects it: `Whizbang.TestAnalyzers` (loaded by every test project through `tests/Directory.Build.props`)
reports **WHIZ609** as an error on the class. Hooks and interfaces on base classes count; a base class in the same
project that is both is reported once, on the base. Keep the hook, which runs whether the test passed or failed, as the
only teardown, and drop the interface:

```csharp
// ❌ Tears down twice (WHIZ609)
public class OrdersTests : IAsyncDisposable {
  [After(Test)]
  public async Task TeardownAsync() { /* drop the test database */ }

  public async ValueTask DisposeAsync() => await TeardownAsync();
}

// ✅ One teardown
public class OrdersTests {
  [After(Test)]
  public async Task TeardownAsync() { /* drop the test database */ }
}
```

A fixture that wraps another (a nested `TestFixture : PostgresTestBase`) calls the wrapped fixture's hook method from its
own hook, not its `DisposeAsync`. When the hook releases a disposable field the fixture creates, CA1001 may ask for the
interface back; suppress it on the class with the reason (the hook disposes it), as the EF Core fixtures do.

---

## Pinning a limitation that justified a decision

When a limitation in a dependency or in PostgreSQL is the reason a design went one way rather than
another, assert the limitation and say in the assertion message which decision rests on it. The test
then does two jobs: it stops the workaround being removed while it is still needed, and it tells
whoever sees it fail that the constraint has lifted and the decision can be revisited.

This matters because the usual failure is silent in the other direction. A limitation gets worked
around, the workaround becomes permanent, and years later nobody remembers whether it is still
necessary. A test that fails the day the limitation disappears is the only thing that reliably
surfaces that.

```csharp
await Assert.That(async () => await create.ExecuteNonQueryAsync(cancellationToken))
  .Throws<PostgresException>()
  .Because($"a cast to {target} is not immutable, so no expression index can carry it. This "
    + "refusal is the entire reason the date and time family is stored as a number rather than "
    + "as text: a number reaches an immutable cast and a timestamp does not. IF THIS ASSERTION "
    + "FAILS BECAUSE POSTGRESQL NOW ACCEPTS THE INDEX, that storage decision was made to work "
    + "around a limit that no longer exists and should be revisited.");
```

Three things make one of these useful:

- **Assert the limitation, not a symptom of it.** Ask the dependency to do the thing and require the
  refusal. Asserting the workaround's output instead passes whether or not the constraint still holds.
- **Name the decision in the message**, with enough of the reasoning that a reader who did not make it
  can judge whether to revisit. A message that only restates the failure is no better than none.
- **Say plainly that the failure is the signal**, in words that survive being read out of context in a
  CI log. Upper case earns its keep here, because the reader is someone who did not expect a failure.

Where a decision is already scheduled to change, the same form says so, and the test becomes a
checklist item rather than a surprise:

```csharp
.Because("an identifier held in a value object stores byte for byte what a bare one stores, and "
  + "still loses the index, because the converter guard is a blanket one. THIS ASSERTION IS "
  + "EXPECTED TO FAIL when the value-object phase of plans/archive/lens-full-index-coverage.md lands: at "
  + "that point the destination becomes containment and this line should be inverted rather than "
  + "deleted.");
```

Do not use this for a limitation nobody worked around, or for one that cannot change: an inherent
property is documentation, not a tripwire. Reserve it for the case where somebody paid a cost, so that
the cost can be recovered when the reason for it goes away.

## TUnit Assertions

### ✅ CORRECT - TUnit Fluent Assertions

```csharp
// Equality
await Assert.That(actual).IsEqualTo(expected);
await Assert.That(value).IsNotEqualTo(other);

// Null checks
await Assert.That(result).IsNotNull();
await Assert.That(result).IsNull();

// Boolean
await Assert.That(condition).IsTrue();
await Assert.That(condition).IsFalse();

// Collections
await Assert.That(list).HasCount().EqualTo(3);
await Assert.That(list).IsEmpty();
await Assert.That(list).Contains(item);

// Strings
await Assert.That(text).IsEqualTo("expected");
await Assert.That(text).Contains("substring");
await Assert.That(text).StartsWith("prefix");

// Exceptions
await Assert.That(async () => await service.FailAsync())
    .ThrowsAsync<InvalidOperationException>();

// Numeric comparisons
await Assert.That(value).IsGreaterThan(10);
await Assert.That(value).IsLessThan(100);
await Assert.That(value).IsBetween(10, 100);
```

### IsNotNull on a nullable value type (WHIZ603)

Before TUnit 1.13.8, `IsNotNull()` on a `Nullable<T>` subject (`int?`, `TimeSpan?`, `DateTimeOffset?`,
`Guid?`) **passed when the value was null**. The overload mapped the subject through `.Value`; on null that
threw, the mapping recorded the exception with a default `T`, and the null check read only the default,
which is never null. Every such assertion verified nothing. The repository now runs a TUnit past the fix,
and the rule stays as a style rule: `HasValue`, or the expected value itself, says what the test means.

The build rejects it: `Whizbang.TestAnalyzers` (loaded by every test project through
`tests/Directory.Build.props` and `samples/Directory.Build.props`) reports **WHIZ603** as an error on
the call. Assert something a null subject fails instead:

```csharp
// ❌ Passes on null: verifies nothing (WHIZ603)
await Assert.That(sample.OldestAge).IsNotNull();

// ✅ Fails on null
await Assert.That(sample.OldestAge.HasValue).IsTrue();
// ✅ Better, when the value is known: fails on null and on a wrong value
await Assert.That(sample.OldestAge).IsEqualTo(TimeSpan.FromMinutes(5));
```

When the test goes on to use the value, assert `HasValue` and then read `.Value`. A chained form such as
`IsNotNull().And.IsEqualTo(x)` is rejected too: drop the `IsNotNull()` and assert the value on the
nullable directly.

TUnit 1.13.8 fixed the check upstream. `PinnedTUnitNullableLimitationTests` in
`Whizbang.TestAnalyzers.Tests` pins the fixed behavior (see "Pinning a limitation that justified a
decision" above) and fails if TUnit ever lets the call pass again.

### ❌ WRONG - Other framework assertions

```csharp
// ❌ xUnit style - DON'T USE
Assert.Equal(expected, actual);
Assert.NotNull(result);
Assert.True(condition);
Assert.Throws<Exception>(() => method());

// ❌ NUnit style - DON'T USE
Assert.AreEqual(expected, actual);
Assert.IsNotNull(result);
Assert.IsTrue(condition);
Assert.Throws<Exception>(() => method());

// ❌ MSTest style - DON'T USE
Assert.AreEqual(expected, actual);
Assert.IsNotNull(result);
Assert.IsTrue(condition);
```

---

## Property-Based Test Metadata

Use `[Property]` attribute for categorization and filtering:

```csharp
[Test]
[Property("Category", "Integration")]
[Property("Priority", "High")]
public async Task Integration_CreateOrderFlow_ProcessesCorrectlyAsync() {
    // Test implementation
}

// Run only integration tests
// dotnet run -- --treenode-filter "/*/*/*/*[Category=Integration]"
```

---

## Rocks Mocking Library

Rocks is a **source-generated** mocking library (AOT compatible, zero reflection).

### Basic Pattern

```csharp
using Rocks;

[Test]
public async Task ProcessOrder_CallsRepository_SavesOrderAsync() {
    // Arrange - Create expectations
    var expectations = Rock.Create<IOrderRepository>();

    // Setup method expectations
    expectations.Methods()
        .SaveAsync(Arg.Any<Order>())
        .Returns(Task.CompletedTask);

    expectations.Methods()
        .GetByIdAsync(Arg.Is<Guid>(id => id != Guid.Empty))
        .Returns(Task.FromResult(new Order { Id = Guid.CreateVersion7() }));

    // Get mock instance
    var mockRepository = expectations.Instance();
    var service = new OrderService(mockRepository);

    // Act
    var order = new Order { Id = Guid.CreateVersion7() };
    await service.ProcessAsync(order);

    // Assert - Verify expectations were met
    expectations.Verify();
}
```

### Key Rocks Concepts

**1. Create Expectations:**
```csharp
var expectations = Rock.Create<IMyInterface>();
```

**2. Setup Method Returns:**
```csharp
// Simple return value
expectations.Methods().CalculateTotal()
    .Returns(100.50m);

// Async return
expectations.Methods().GetDataAsync()
    .Returns(Task.FromResult(data));

// Multiple setups for same method (different args)
expectations.Methods().ProcessAsync(Arg.Is<Order>(o => o.Id == orderId1))
    .Returns(Task.FromResult(true));
expectations.Methods().ProcessAsync(Arg.Is<Order>(o => o.Id == orderId2))
    .Returns(Task.FromResult(false));
```

**3. Argument Matching:**
```csharp
// Any value
expectations.Methods().ProcessAsync(Arg.Any<Order>())
    .Returns(Task.CompletedTask);

// Specific value
expectations.Methods().GetByIdAsync(Arg.Is<Guid>(specificId))
    .Returns(Task.FromResult(order));

// Predicate matching
expectations.Methods().ProcessAsync(Arg.Is<Order>(o => o.TotalAmount > 100))
    .Returns(Task.FromResult(true));
```

**4. Get Mock Instance:**
```csharp
var mock = expectations.Instance();
```

**5. Verify Calls:**
```csharp
expectations.Verify();  // Throws if expected calls didn't happen
```

### Rocks vs Moq

**Key Differences:**

| Feature | Rocks | Moq |
|---------|-------|-----|
| Generation | Source-generated | Reflection-based |
| AOT Compatible | ✅ Yes | ❌ No |
| Debuggable | ✅ Can step into mock code | ❌ Dynamic proxy |
| Performance | ✅ Faster (compile-time) | ⚠️ Slower (runtime) |
| API Style | Different | Traditional |

**Migration Note:** Don't use Moq patterns with Rocks - the API is different!

---

## Bogus Fake Data Generation

Bogus generates realistic fake data for tests.

### Basic Faker<T> Pattern

```csharp
using Bogus;

var orderFaker = new Faker<Order>()
    .RuleFor(o => o.Id, f => Guid.CreateVersion7())  // UUIDv7 for time-ordered IDs
    .RuleFor(o => o.CustomerId, f => Guid.CreateVersion7())
    .RuleFor(o => o.TotalAmount, f => f.Finance.Amount(10, 1000))
    .RuleFor(o => o.CreatedAt, f => f.Date.Recent(30))
    .RuleFor(o => o.Status, f => f.PickRandom<OrderStatus>())
    .RuleFor(o => o.Items, f => new Faker<OrderItem>()
        .RuleFor(i => i.ProductId, f => Guid.CreateVersion7())
        .RuleFor(i => i.Quantity, f => f.Random.Int(1, 10))
        .RuleFor(i => i.Price, f => f.Finance.Amount(5, 500))
        .Generate(f.Random.Int(1, 5)));

// Generate single instance
var order = orderFaker.Generate();

// Generate collection
var orders = orderFaker.Generate(50);
```

### Common Bogus Patterns

**Person Data:**
```csharp
var customerFaker = new Faker<Customer>()
    .RuleFor(c => c.Id, f => Guid.CreateVersion7())
    .RuleFor(c => c.FirstName, f => f.Name.FirstName())
    .RuleFor(c => c.LastName, f => f.Name.LastName())
    .RuleFor(c => c.FullName, f => f.Name.FullName())
    .RuleFor(c => c.Email, f => f.Internet.Email())
    .RuleFor(c => c.Phone, f => f.Phone.PhoneNumber())
    .RuleFor(c => c.DateOfBirth, f => f.Date.Past(50, DateTime.Now.AddYears(-18)));
```

**Address Data:**
```csharp
var addressFaker = new Faker<Address>()
    .RuleFor(a => a.Street, f => f.Address.StreetAddress())
    .RuleFor(a => a.City, f => f.Address.City())
    .RuleFor(a => a.State, f => f.Address.State())
    .RuleFor(a => a.PostalCode, f => f.Address.ZipCode())
    .RuleFor(a => a.Country, f => f.Address.Country());
```

**Commerce Data:**
```csharp
var productFaker = new Faker<Product>()
    .RuleFor(p => p.Id, f => Guid.CreateVersion7())
    .RuleFor(p => p.Name, f => f.Commerce.ProductName())
    .RuleFor(p => p.Description, f => f.Commerce.ProductDescription())
    .RuleFor(p => p.Price, f => f.Finance.Amount(10, 1000))
    .RuleFor(p => p.Category, f => f.Commerce.Categories(1)[0])
    .RuleFor(p => p.Ean, f => f.Commerce.Ean13());
```

**Date/Time Data:**
```csharp
var eventFaker = new Faker<Event>()
    .RuleFor(e => e.StartDate, f => f.Date.Future())
    .RuleFor(e => e.EndDate, (f, e) => f.Date.Future(refDate: e.StartDate))
    .RuleFor(e => e.CreatedAt, f => f.Date.Recent(7))
    .RuleFor(e => e.UpdatedAt, (f, e) => f.Date.Between(e.CreatedAt, DateTime.Now));
```

### Locale Support

```csharp
// Default: en (English)
var faker = new Faker();

// Brazilian Portuguese
var fakerPtBr = new Faker("pt_BR");
var name = fakerPtBr.Name.FullName();  // "Carlos Henrique"

// French
var fakerFr = new Faker("fr");
var name = fakerFr.Name.FullName();  // "Jean-Pierre Dubois"

// Set locale for Faker<T>
var customerFaker = new Faker<Customer>("pt_BR")
    .RuleFor(c => c.Name, f => f.Name.FullName());
```

### Deterministic Generation (Reproducible Tests)

```csharp
// Use seed for reproducible fake data
var seed = 12345;
var faker = new Faker<Order>()
    .UseSeed(seed)
    .RuleFor(o => o.Id, f => Guid.CreateVersion7())
    .RuleFor(o => o.TotalAmount, f => f.Finance.Amount(10, 1000));

// Same seed = same data
var orders1 = faker.Generate(10);
var orders2 = faker.Generate(10);
// orders1 and orders2 will be identical
```

### Integration with Tests

```csharp
public class OrderServiceTests {
    private readonly Faker<Order> _orderFaker;
    private readonly Faker<Customer> _customerFaker;

    public OrderServiceTests() {
        _orderFaker = new Faker<Order>()
            .RuleFor(o => o.Id, f => Guid.CreateVersion7())
            .RuleFor(o => o.TotalAmount, f => f.Finance.Amount(10, 1000))
            .RuleFor(o => o.Status, f => OrderStatus.Pending);

        _customerFaker = new Faker<Customer>()
            .RuleFor(c => c.Id, f => Guid.CreateVersion7())
            .RuleFor(c => c.Email, f => f.Internet.Email());
    }

    [Test]
    public async Task BulkProcessOrders_ManyOrders_ProcessesAllAsync() {
        // Arrange - Generate realistic test data
        var orders = _orderFaker.Generate(100);
        var service = new OrderService();

        // Act
        var results = await service.ProcessManyAsync(orders);

        // Assert
        await Assert.That(results).HasCount().EqualTo(100);
        await Assert.That(results.All(r => r.Success)).IsTrue();
    }
}
```

---

## Property Tests with FsCheck

FsCheck generates inputs for a property; TUnit stays the test framework. There is no FsCheck
runner integration here: a property runs inside an ordinary `[Test]` through
`Helpers/PropertyCheck.Run`, which throws on the first counterexample, so the TUnit test fails with
the property name, the input that broke it and the seed.

```csharp
using FsCheck;          // Gen<T> and friends live in the root namespace
using FsCheck.Fluent;   // Prop.ForAll, Gen.Choose, ArbMap.Default ...

[Test]
[Category("Property")]
public async Task FromCanonical_AnyDerivations_AreStableAndSortBySourceThenOrdinalAsync() {
    var property = Prop.ForAll(_pair.ToArbitrary(), pair => _holdsFor(pair));

    await Assert.That(() => PropertyCheck.Run(nameof(DerivedIdentityPropertyTests), property, maxTest: 500, seed: 0x5EED_0D1D))
      .ThrowsNothing();
}
```

Rules:

- **Fixed seed, modest `maxTest`.** Properties run in the unit suite on every PR; a fixed seed makes CI and
  local runs explore the same inputs, so a failure always reproduces. Change the seed locally to explore.
- **Pick properties whose failure is a real bug**: ordering, round-trips, invariants between flags. Prove the
  property can fail by breaking the code under test once before trusting it.
- **Keep `using FsCheck;`.** OpenSSF Scorecard's Fuzzing check detects FsCheck only by a literal
  `using FsCheck;` in a `.cs` file; `using FsCheck.Fluent;` does not match. The using must reference
  something real (`Gen<T>`, `Property`, `Config`, `Check`) or `dotnet format` removes it and the check drops
  to 0. `Helpers/PropertyCheck.cs` keeps one for that reason.
- **Test projects only.** FsCheck is referenced from the test projects that use it (today
  `Whizbang.Core.Tests`); nothing that ships depends on it.

Examples: `ValueObjects/Uuid7GeneratorPropertyTests.cs`, `Messaging/DerivedIdentityPropertyTests.cs`,
`ValueObjects/TrackedGuidPropertyTests.cs` in `tests/Whizbang.Core.Tests`.

---

## Common Mistakes

### ❌ Mistake 1: Using wrong filter syntax

```bash
# WRONG
dotnet test --filter "ClassName=OrderServiceTests"

# CORRECT
dotnet run -- --treenode-filter "/*/*/OrderServiceTests/*"
```

### ❌ Mistake 2: Forgetting Async suffix

```csharp
// WRONG
[Test]
public async Task ProcessOrder_ValidInput_ReturnsSuccess() { }

// CORRECT
[Test]
public async Task ProcessOrder_ValidInput_ReturnsSuccessAsync() { }
```

### ❌ Mistake 3: Using xUnit/NUnit assertions

```csharp
// WRONG
Assert.Equal(expected, actual);
Assert.NotNull(result);

// CORRECT
await Assert.That(actual).IsEqualTo(expected);
await Assert.That(result).IsNotNull();
```

### ❌ Mistake 4: Using Moq patterns with Rocks

```csharp
// WRONG (Moq style)
var mock = new Mock<IRepository>();
mock.Setup(r => r.GetAsync(It.IsAny<Guid>())).ReturnsAsync(data);

// CORRECT (Rocks style)
var expectations = Rock.Create<IRepository>();
expectations.Methods().GetAsync(Arg.Any<Guid>()).Returns(Task.FromResult(data));
var mock = expectations.Instance();
```

### ❌ Mistake 5: Wrong coverage collection

```bash
# WRONG
dotnet test --collect:"XPlat Code Coverage"

# CORRECT
dotnet run -- --coverage --coverage-output-format cobertura
```

### ❌ Mistake 6: Using Guid.NewGuid() instead of Guid.CreateVersion7()

```csharp
// WRONG - Random GUIDs cause database index fragmentation
var order = new Order { Id = Guid.NewGuid() };

// CORRECT - UUIDv7 is time-ordered, database-friendly
var order = new Order { Id = Guid.CreateVersion7() };
```

### ❌ Mistake 7: Using Task.Delay or polling in async tests (CRITICAL)

**NEVER use `Task.Delay`, `Thread.Sleep`, or polling loops to wait for async operations in tests.** These create race conditions that cause flaky failures under CI load. Increasing timeouts is NOT a fix — it masks the problem.

**Always use proper synchronization primitives** in test fakes/helpers:

```csharp
// ❌ WRONG - Flaky under load, race condition
sut.QueueMessage(message);
await Task.Delay(500); // Hope the timer fires in time
await Assert.That(fakeCoordinator.CallCount).IsGreaterThanOrEqualTo(1);

// ❌ ALSO WRONG - Polling is just Task.Delay with extra steps
await AsyncTestHelpers.WaitForConditionAsync(
  () => fakeCoordinator.CallCount >= 1,
  TimeSpan.FromSeconds(5));

// ✅ CORRECT - Deterministic completion signal
// In the test fake:
public class FakeCoordinator {
  private readonly SemaphoreSlim _called = new(0, 1);
  public Task WaitForCallAsync(TimeSpan timeout) => _called.WaitAsync(timeout);
  public Task ProcessWorkBatchAsync(...) {
    // ... do work ...
    _called.Release();
    return Task.CompletedTask;
  }
}

// In the test:
sut.QueueMessage(message);
await fakeCoordinator.WaitForCallAsync(TimeSpan.FromSeconds(10)); // Signal, not delay
await Assert.That(fakeCoordinator.CallCount).IsGreaterThanOrEqualTo(1);
```

**Boy Scout Rule applies**: when encountering existing tests that use `Task.Delay` or polling, refactor them to use completion signals.

---

## Quick Reference

### Running Tests
```bash
# All tests
dotnet test

# All tests (preferred with TUnit)
dotnet run

# Specific class
dotnet run -- --treenode-filter "/*/*/MyTestClass/*"

# With coverage
dotnet run -- --coverage --coverage-output-format cobertura

# Integration tests only
dotnet run -- --treenode-filter "/*/*/*/*[Category=Integration]"
```

### Test Template
```csharp
[Test]
public async Task Method_Scenario_ExpectedOutcomeAsync() {
    // Arrange
    var sut = new SystemUnderTest();

    // Act
    var result = await sut.MethodAsync();

    // Assert
    await Assert.That(result).IsNotNull();
}
```

### Mock Template (Rocks)
```csharp
var expectations = Rock.Create<IMyInterface>();
expectations.Methods().MyMethodAsync(Arg.Any<T>())
    .Returns(Task.FromResult(expectedValue));
var mock = expectations.Instance();

// Use mock...

expectations.Verify();
```

### Fake Data Template (Bogus)
```csharp
var faker = new Faker<MyClass>()
    .RuleFor(x => x.Id, f => Guid.CreateVersion7())
    .RuleFor(x => x.Name, f => f.Name.FullName())
    .RuleFor(x => x.Amount, f => f.Finance.Amount(10, 1000));

var instance = faker.Generate();
var collection = faker.Generate(50);
```

---

## See Also

- [TUnit Official Documentation](https://tunit.dev/)
- [Rocks GitHub Repository](https://github.com/JasonBock/Rocks)
- [Bogus GitHub Repository](https://github.com/bchavez/Bogus)
- [Microsoft.Testing.Platform Documentation](https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-platform-intro)
