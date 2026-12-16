# AOT Compatibility Requirements

**Zero Reflection - Native AOT from Day One**

Whizbang is designed for **strict AOT compatibility** with zero reflection. This document defines the absolute requirements for library code, sample projects, and test projects.

---

## Table of Contents

1. [Strict Rules by Project Type](#strict-rules-by-project-type)
2. [What Triggers AOT Incompatibility](#what-triggers-aot-incompatibility)
3. [AOT-Compatible Alternatives](#aot-compatible-alternatives)
4. [Verification Process](#verification-process)
5. [Common Mistakes](#common-mistakes)

---

## Strict Rules by Project Type

### Library Code (ABSOLUTE - Zero Tolerance)

**Requirements:**
- ✅ **ZERO reflection** - No exceptions
- ✅ All type discovery via source generators
- ✅ Must compile with `<PublishAot>true</PublishAot>`
- ✅ Must publish as native AOT binary
- ✅ Must use source-generated serialization
- ✅ Must use Vogen for value objects

**Forbidden:**
- ❌ **NEVER** use `Type.GetType()`
- ❌ **NEVER** use `Activator.CreateInstance()`
- ❌ **NEVER** use `Assembly.GetTypes()`
- ❌ **NEVER** use `MethodInfo.Invoke()`
- ❌ **NEVER** use reflection-based serializers
- ❌ **NEVER** use `Expression.Compile()` (runtime compilation)
- ❌ **NEVER** use `DynamicMethod` or dynamic code generation
- ❌ **NEVER** use `MakeGenericType()` or `MakeGenericMethod()`

**Project File Configuration:**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>

    <!-- AOT Publishing -->
    <PublishAot>true</PublishAot>
    <InvariantGlobalization>false</InvariantGlobalization>
    <IlcOptimizationPreference>Speed</IlcOptimizationPreference>

    <!-- Trim warnings as errors -->
    <TrimmerSingleWarn>false</TrimmerSingleWarn>
    <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
    <EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer>
    <EnableAotAnalyzer>true</EnableAotAnalyzer>
  </PropertyGroup>
</Project>
```

---

### Sample Projects (ABSOLUTE - Demonstrate End-to-End)

Sample projects exist to **dogfood** the library and demonstrate real-world AOT usage.

**Requirements:**
- ✅ **ZERO reflection** (same as library)
- ✅ Must publish and run as native AOT binary
- ✅ Demonstrate end-to-end AOT workflow
- ✅ Use library patterns (no workarounds)
- ✅ `<PublishAot>true</PublishAot>` in all sample projects

**Purpose:**
- Demonstrate what users will do
- Validate library AOT compatibility
- Showcase best practices
- Prove real-world viability

**Forbidden:**
- ❌ **NO** reflection-based workarounds
- ❌ **NO** hacks that users wouldn't use
- ❌ **NO** bypassing library features
- ❌ **NO** "but it's just a sample" excuses

**If sample needs a feature the library doesn't provide:**
1. ⛔ STOP work on sample
2. 📝 Identify what's needed
3. 🔧 Implement in library first
4. ✅ Add tests to library
5. ✅ THEN use it in sample

**Example Projects:**
```
samples/
└── ECommerce/
    ├── ECommerce.OrderService.API/      # Must be AOT
    ├── ECommerce.BFF.API/               # Must be AOT
    ├── ECommerce.InventoryWorker/       # Must be AOT
    ├── ECommerce.PaymentWorker/         # Must be AOT
    └── ... (all must be AOT compatible)
```

---

### Test Projects (PREFERRED but Not Required)

**Requirements:**
- ⚠️ AOT compatibility **preferred** but not required
- ✅ TUnit is source-generated (AOT compatible by default)
- ✅ Rocks is source-generated (AOT compatible by default)
- ✅ Bogus is AOT compatible
- ✅ **Prefer** AOT-compatible patterns even in tests

**Why not required:**
- Some testing utilities use reflection
- Test frameworks may need dynamic proxies
- Cost/benefit: test code doesn't ship to production

**However:**
- Use AOT-compatible tools when available (TUnit, Rocks)
- Avoid reflection-heavy test patterns
- Don't create bad habits in test code

**Project File Configuration:**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>

    <!-- Test project settings -->
    <IsPackable>false</IsPackable>
    <OutputType>Exe</OutputType>

    <!-- Optional: Enable AOT analysis even in tests -->
    <EnableAotAnalyzer>true</EnableAotAnalyzer>
  </PropertyGroup>
</Project>
```

---

## What Triggers AOT Incompatibility

### ❌ Reflection

```csharp
// ❌ Type.GetType - Runtime type lookup
Type orderType = Type.GetType("MyApp.Domain.Order");

// ❌ Assembly.GetTypes - Enumerating types
var types = Assembly.GetExecutingAssembly().GetTypes();

// ❌ typeof(T).GetProperties - Reflection on properties
var properties = typeof(Order).GetProperties();

// ❌ Activator.CreateInstance - Dynamic instantiation
var instance = Activator.CreateInstance(orderType);

// ❌ MethodInfo.Invoke - Reflection-based method invocation
MethodInfo method = type.GetMethod("ProcessOrder");
method.Invoke(instance, new object[] { order });

// ❌ Generic methods with MakeGenericMethod
MethodInfo genericMethod = typeof(Repository<>).GetMethod("SaveAsync");
MethodInfo boundMethod = genericMethod.MakeGenericMethod(typeof(Order));
```

---

### ❌ Dynamic Code Generation

```csharp
// ❌ Expression.Compile - Runtime compilation
Expression<Func<Order, bool>> expr = o => o.TotalAmount > 100;
var compiled = expr.Compile();  // Runtime compilation!

// ❌ DynamicMethod - Emit IL at runtime
DynamicMethod method = new DynamicMethod("Add", typeof(int), new[] { typeof(int), typeof(int) });
ILGenerator il = method.GetILGenerator();
il.Emit(OpCodes.Ldarg_0);
// ...

// ❌ Runtime type creation
var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(...);
```

---

### ❌ Reflection-Based Serializers

```csharp
// ❌ System.Text.Json without source generation
var json = JsonSerializer.Serialize(order);  // Uses reflection by default!

// ❌ BinaryFormatter (also obsolete)
var formatter = new BinaryFormatter();
formatter.Serialize(stream, order);

// ❌ Newtonsoft.Json (reflection-based)
var json = JsonConvert.SerializeObject(order);
```

---

### ❌ Late Binding

```csharp
// ❌ dynamic keyword
dynamic obj = GetSomeObject();
obj.ProcessOrder();  // Late binding!

// ❌ COM Interop (uses late binding)
dynamic excel = Activator.CreateInstance(Type.GetTypeFromProgID("Excel.Application"));
```

---

## AOT-Compatible Alternatives

### ✅ Source Generators

Replace reflection with source generators that analyze code at compile time.

**Whizbang Uses:**

```csharp
// ✅ ReceptorDiscoveryGenerator - Finds IReceptor<TMessage, TResponse> implementations
// Generated at compile time, zero reflection

// In your code, just implement the interface:
public class OrderReceptor : IReceptor<CreateOrder, OrderCreated> {
    public async Task<OrderCreated> ReceiveAsync(CreateOrder message) {
        // Implementation
    }
}

// Source generator discovers this and generates routing code
```

---

### ✅ Vogen for Value Objects

```csharp
// ✅ Source-generated value objects (AOT compatible)
[ValueObject<Guid>]
public readonly partial struct OrderId { }

[ValueObject<Guid>]
public readonly partial struct CustomerId { }

// Usage
var orderId = OrderId.From(Guid.CreateVersion7());
var customerId = CustomerId.From(Guid.CreateVersion7());
```

**Vogen generates:**
- Value equality
- Validation
- Serialization support
- All without reflection!

---

### ✅ System.Text.Json with Source Generation

```csharp
// Define JSON context with source generation
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(Customer))]
[JsonSerializable(typeof(List<Order>))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class AppJsonSerializerContext : JsonSerializerContext { }

// Usage - AOT compatible!
var json = JsonSerializer.Serialize(order, AppJsonSerializerContext.Default.Order);
var order = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.Order);
```

**No reflection needed!**

---

### ✅ Explicit Type Handling

Instead of reflection, use explicit type handling with source generators or manual code.

**❌ Reflection-based:**
```csharp
// ❌ Dynamic dispatch based on runtime type
var handler = _serviceProvider.GetService(Type.GetType($"MyApp.Handlers.{message.GetType().Name}Handler"));
```

**✅ Source-generated:**
```csharp
// ✅ Generated dispatch code (from ReceptorDiscoveryGenerator)
public ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) {
    if (messageType == typeof(CreateOrder)) {
        var receptor = _serviceProvider.GetRequiredService<IReceptor<CreateOrder, OrderCreated>>();
        return async msg => (TResult)(object)await receptor.ReceiveAsync((CreateOrder)msg);
    }
    if (messageType == typeof(UpdateOrder)) {
        var receptor = _serviceProvider.GetRequiredService<IReceptor<UpdateOrder, OrderUpdated>>();
        return async msg => (TResult)(object)await receptor.ReceiveAsync((UpdateOrder)msg);
    }
    return null;
}
```

All types known at compile time!

---

### ✅ UUIDv7 for Identifiers

```csharp
// ✅ Use Guid.CreateVersion7() for time-ordered, database-friendly IDs
var orderId = OrderId.From(Guid.CreateVersion7());

// EF Core 10 translates this to native uuidv7() in PostgreSQL 18+
// No reflection, no special serialization needed
```

---

## Verification Process

### Build-Time Verification

```bash
# Clean and build with AOT analysis
dotnet clean
dotnet build -c Release

# Look for AOT warnings (IL2XXX, IL3XXX)
# Example warnings to watch for:
# IL2026: Using member 'X' which has 'RequiresUnreferencedCodeAttribute'
# IL2087: Target parameter 'X' in 'Y' requires dynamic access
# IL3050: Using member 'X' which has 'RequiresDynamicCodeAttribute'
```

**Treat AOT warnings as errors!**

```xml
<PropertyGroup>
  <!-- Make AOT warnings into errors -->
  <WarningsAsErrors>IL2026;IL2087;IL3050</WarningsAsErrors>
</PropertyGroup>
```

---

### Run-Time Verification: the native AOT test host

The analyzers miss reflection behind an unannotated third-party API and anything that fails only when run, and every
test suite runs on the JIT, where reflection works. `tests/Whizbang.NativeAot.Integration.Tests` (#3121) is published
with `PublishAot` and run as a native executable by `Test · Native AOT` in `.github/workflows/ci.yml`, against a real
PostgreSQL. It is a required check for every change that touches a path in `.github/native-aot-paths.txt` (a file
the host compiles from outside its folder must be listed there; a Pester test reads the project file to check). A
path a consumer service runs natively belongs there: dispatch, receptors, tag payloads, the combined JSON options, and
the drivers once each can be compiled by ILC (the `WhizbangNativeAotDapper` and `WhizbangNativeAotEFCore` switches in
its project file). A JIT test cannot show that something works without reflection, so do not name one
`..._IsAotCompatible` or `..._NoReflection`.

```bash
# Publish and run it (Linux needs clang and zlib1g-dev). PublishAot is set in the project: never pass
# -p:PublishAot, which reaches the netstandard2.0 generators and fails them (NETSDK1207).
dotnet publish tests/Whizbang.NativeAot.Integration.Tests -c Release -f net11.0 -r linux-x64 -o artifacts/native-aot
WHIZBANG_NATIVEAOT_POSTGRES='Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres' \
  artifacts/native-aot/Whizbang.NativeAot.Integration.Tests
```

### Run-Time Verification: the native AOT GraphQL host

`tests/Whizbang.NativeAot.GraphQL.Tests` (#3142) does the same for `Whizbang.Transports.HotChocolate`, which runs on
HotChocolate 16, not yet clean under native AOT. It runs, as a native executable, schema creation with the transport's
own fields, a query, a Whizbang-generated mutation dispatched to its receptor, string filters and sorts, a
`[WhizbangId]` equality filter and a DataLoader. It imports the package's `buildTransitive` targets directly, as NuGet
imports them for a consumer, so it proves the HotChocolate trimming roots the package ships are enough. The value-type
filters and sorts HotChocolate cannot yet run natively (an int, a Guid equality, a `[WhizbangId]` `in` list, a decimal sort,
an enum filter; ChilliCream/graphql-platform#11410) are expected-failure
tests (`ValueTypeFilterKnownFailureTests`) that assert the current error and so fail once HotChocolate fixes the path:
turn each into an ordinary test then. Never skip one.

HotChocolate's assemblies produce trim and AOT warnings, one per assembly (`IL2104`, `IL3053`), so the publish does not
fail on them; `native-aot-warnings.txt` in the project lists every one, and `.github/scripts/Test-NativeAotWarningBaseline.ps1`
fails `Test · Native AOT GraphQL` on a warning the list does not have and on an entry the publish no longer reports.
Whizbang's assemblies and the host report each warning at its call site and must have none. It runs when a change
touches `.github/native-aot-graphql-paths.txt`, and needs no database.

```bash
dotnet publish tests/Whizbang.NativeAot.GraphQL.Tests -c Release -f net11.0 -r linux-x64 -o artifacts/native-aot-graphql \
  -fileLoggerParameters:"Verbosity=minimal;LogFile=artifacts/native-aot-graphql-publish.log"
pwsh .github/scripts/Test-NativeAotWarningBaseline.ps1 -Log artifacts/native-aot-graphql-publish.log \
  -Baseline tests/Whizbang.NativeAot.GraphQL.Tests/native-aot-warnings.txt
artifacts/native-aot-graphql/Whizbang.NativeAot.GraphQL.Tests
```

### Dapper: every call site generated by Dapper.AOT

Dapper's own mapper emits IL at run time, which native AOT cannot run, and Dapper carries no trim or AOT annotations,
so the library analyzers never see it: only ILC does (#3136). `Whizbang.Data.Dapper.Postgres` therefore enables
Dapper.AOT (`[module: DapperAot]` in `DapperAotModule.cs`, `Dapper.AOT` in `InterceptorsNamespaces`), which replaces
each Dapper call with code generated at build time. A call it cannot generate is either a build error (its `DAP`
diagnostics, under `TreatWarningsAsErrors`) or left on the runtime mapper, which fails the native AOT test host's
publish. Write every Dapper call in a shape it supports:

- **SQL and arguments directly, never a `CommandDefinition`**: the generator cannot read SQL inside one.
- **A concrete row and argument type at the call**: no generic `T`, no `object` argument built elsewhere, no
  value-tuple result (use a named record), no array result (`ExecuteScalarAsync<Guid[]>`: DAP037).
- **Rows the generated code can reach**: `internal`, not `private` or `protected` nested types.
- **The attributed connection, never the `NpgsqlConnection`** (WHIZ614): a generated call assigns its connection to
  the command it created, which `WhizbangNpgsqlCommand` unwraps to the connection inside. A transaction must belong to
  the very connection a generated call names, which the attributed wrapper's never does, so a transactional statement
  runs as a `PostgresStatement` (the event type rename tool).
- **No cancellation with SQL chosen at run time**: Dapper.AOT 1.1.0 takes a call's token from a `CancellationToken`
  member of its arguments, and when the SQL is not a constant the code it generates for that does not compile (it
  reads a `cmd` it never declares). Such a call runs as a `PostgresStatement` (the stores' statements) or a command of
  its own (`CreateCoordinatorCommand`) instead. A constant SQL string with a token member is fine.
- **Never through `IDbExecutor`**: its generic, `object`-argument calls are reflection by construction. The
  `Whizbang.Data.Dapper.Custom` base stores run their statements through protected virtual members whose defaults use
  it; the PostgreSQL stores override them. Their contract suites run with an executor that fails every call
  (`RefusingDbExecutor`), so a statement that reaches it fails on the JIT, not in a native service.
- **No runtime registration under native AOT**: `SqlMapper.AddTypeHandler` throws there. The `TrackedGuid` handler is
  registered only behind `RuntimeFeature.IsDynamicCodeSupported`, which ILC evaluates at build time.

### Publish-Time Verification

CI publishes every runnable sample with native AOT on Linux every night on `develop`
(`.github/workflows/samples-aot.yml`, #3117) and fails on any publish error or IL2xxx/IL3xxx warning. It is not run
on pull requests (about 45 minutes); a failing night opens, or rewrites, one issue labeled `ci-nightly` with the run
link and the samples table, and the first passing night closes it. Dispatch the workflow on a branch to check a change
before it merges. Run the same check locally (Linux, with `clang` and `zlib1g-dev`):

```bash
pwsh .github/scripts/Publish-SamplesAot.ps1

# Or one sample. Ask for AOT through WhizbangSamplesPublishAot, never -p:PublishAot=true: a global PublishAot
# reaches the netstandard2.0 source generators the sample references and fails there (NETSDK1207).
# -f: the standalone samples restore for net10.0 and net11.0, so a publish names one (NETSDK1129).
dotnet publish samples/CentralService/CentralService.Sample.csproj -c Release -f net11.0 -r linux-x64 \
  -p:WhizbangSamplesPublishAot=true

# Verify binary is native (not managed)
file samples/CentralService/bin/Release/net11.0/linux-x64/publish/CentralService.Sample
# Should show: "ELF 64-bit LSB executable" (not "PE32")
```

- A library sample (no host of its own) is published as a native shared library with its assembly rooted
  (`samples/Directory.Build.targets`), so the native compiler reads all of it rather than nothing.
- A sample that cannot pass yet is listed in `.github/samples-aot-known-failures.txt` with the issue that owns it.
  The job also fails when a listed sample starts passing, so remove its line in the change that fixes it.
- An `MSB4057: The target "_PrepareTrimConfiguration" does not exist` error means a `KnownILLinkPack` pin older than
  the SDK major; every pin must match the root `Directory.Build.targets` (`ILLinkPackPin.Tests.ps1`).

---

### Runtime Verification

```bash
# Run the native binary
./bin/Release/net10.0/linux-x64/publish/ECommerce.OrderService.API

# Verify:
# - Application starts successfully
# - No runtime reflection errors
# - All features work correctly
# - Performance is excellent (native code)
```

---

## Common Mistakes

### ❌ Mistake 1: Using reflection "just this once"

```csharp
// ❌ WRONG - "It's just one line"
var types = Assembly.GetExecutingAssembly().GetTypes()
    .Where(t => t.IsAssignableTo(typeof(IHandler)));

// This breaks AOT completely!
```

**✅ CORRECT:** Use source generator to discover types at compile time.

---

### ❌ Mistake 2: Using default JsonSerializer

```csharp
// ❌ WRONG - Uses reflection by default
var json = JsonSerializer.Serialize(order);
```

**✅ CORRECT:** Use source-generated JsonSerializerContext:

```csharp
var json = JsonSerializer.Serialize(order, AppJsonSerializerContext.Default.Order);
```

---

### ❌ Mistake 3: Workarounds in sample projects

```csharp
// ❌ WRONG - In a sample project
// "The library doesn't support this, so I'll hack it"
private void ManuallyTrackCausation(Order order) {
    // Workaround because library doesn't support causation tracking
}
```

**✅ CORRECT:**
1. Recognize sample needs feature
2. Stop work on sample
3. Implement feature in library (with source generator)
4. Add tests
5. Then use it in sample

---

### ❌ Mistake 4: Forgetting to configure PublishAot

```xml
<!-- ❌ WRONG - Missing PublishAot -->
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
</PropertyGroup>
```

**✅ CORRECT:**

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <PublishAot>true</PublishAot>
  <EnableAotAnalyzer>true</EnableAotAnalyzer>
</PropertyGroup>
```

---

### ❌ Mistake 5: Using Guid.NewGuid()

```csharp
// ❌ WRONG - Random GUID (also causes database issues)
var id = Guid.NewGuid();
```

**✅ CORRECT:**

```csharp
// ✅ UUIDv7 - Time-ordered, database-friendly, AOT compatible
var id = Guid.CreateVersion7();
```

---

### ❌ Mistake 6: Assuming test code doesn't matter

```csharp
// ❌ WRONG - "It's just test code, reflection is fine"
[Test]
public async Task SomeTest() {
    var types = Assembly.GetExecutingAssembly().GetTypes();
    // Creates bad habits, harder to maintain
}
```

**✅ BETTER:** Use AOT-compatible patterns even in tests:

```csharp
[Test]
public async Task SomeTest() {
    // Use explicit types, TUnit, Rocks, Bogus
    // All AOT-compatible
}
```

---

## Quick Reference

### ✅ AOT-Compatible Technologies

- Source generators (Roslyn)
- Vogen (value objects)
- System.Text.Json with `JsonSerializerContext`
- TUnit (testing)
- Rocks (mocking)
- Bogus (fake data)
- EF Core 10 with complex types
- `Guid.CreateVersion7()` (UUIDv7)

### ❌ Avoid for AOT

- `Type.GetType()`, `Activator.CreateInstance()`
- Reflection (`MethodInfo.Invoke`, `PropertyInfo.GetValue`)
- `Expression.Compile()`
- `DynamicMethod`, IL emit
- Default `JsonSerializer` (without source generation)
- `BinaryFormatter`, Newtonsoft.Json
- `dynamic` keyword
- `MakeGenericType()`, `MakeGenericMethod()`

### Build Commands

```bash
# Clean build with AOT analysis
dotnet clean && dotnet build -c Release

# Publish as native AOT
dotnet publish -c Release -r linux-x64

# Run tests
dotnet test
```

### Verification Checklist

- [ ] No IL2XXX or IL3XXX warnings
- [ ] `PublishAot=true` in all library and sample projects
- [ ] Publishes successfully to native binary
- [ ] Native binary runs without errors
- [ ] No reflection in library code
- [ ] No reflection in sample code
- [ ] Source generators handle all type discovery
- [ ] JSON serialization uses `JsonSerializerContext`
- [ ] All IDs use `Guid.CreateVersion7()`

---

## See Also

- [.NET Native AOT Deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)
- [Prepare .NET Libraries for Trimming](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/prepare-libraries-for-trimming)
- [Source Generators](https://learn.microsoft.com/en-us/dotnet/csharp/roslyn-sdk/source-generators-overview)
- [System.Text.Json Source Generation](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/source-generation)
