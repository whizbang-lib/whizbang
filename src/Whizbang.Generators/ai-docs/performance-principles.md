# Performance Principles

**Critical performance patterns for Roslyn incremental source generators**

This document explains the performance-critical patterns that MUST be followed when writing source generators. Ignoring these principles can result in 50-100x slower compilation.

---

## Table of Contents

1. [Overview](#overview)
2. [Syntactic Filtering First](#syntactic-filtering-first)
3. [Every Predicate Is a Named Candidate Method](#every-predicate-is-a-named-candidate-method)
4. [Value Type Records for Caching](#value-type-records-for-caching)
5. [Early Null Returns](#early-null-returns)
6. [Static Methods Where Possible](#static-methods-where-possible)
7. [Keeping Output Cached Across Edits](#keeping-output-cached-across-edits)
8. [Generated Code Must Not Scale One Type](#generated-code-must-not-scale-one-type)
9. [Timing Benchmark](#timing-benchmark)
10. [Performance Impact Summary](#performance-impact-summary)

---

## Overview

**The Four Critical Performance Principles**:

1. **Syntactic Filtering First** - Filter out 95%+ of nodes before semantic analysis
2. **Value Type Records** - Use `sealed record` for all cached data
3. **Early Null Returns** - Exit transform methods as soon as you know node doesn't match
4. **Static Methods** - Use `static` for predicates and transforms where possible

**Failure to follow these principles results in**:
- 50-100x slower compilation
- Poor incremental build performance
- Always-invalidated caches
- Unnecessary allocations

---

## Syntactic Filtering First

### The Golden Rule

> **Filter out 95%+ of nodes before semantic analysis**

**Semantic analysis is EXPENSIVE**. Syntactic checks are CHEAP.

### ✅ CORRECT: Cheap Syntactic Check First

```csharp
var candidates = context.SyntaxProvider.CreateSyntaxProvider(
    // Predicate: SYNTACTIC check only
    predicate: static (node, _) => node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 },

    // Transform: Semantic analysis only on filtered nodes
    transform: static (ctx, ct) => PerformSemanticAnalysis(ctx, ct)
);
```

**What makes this fast?**
- `node is ClassDeclarationSyntax` - Simple type check (microseconds)
- `BaseList.Types.Count: > 0` - Property access (microseconds)
- Filters out ~99% of syntax nodes (comments, methods, properties, etc.)
- Only classes with base types reach semantic analysis

---

### ❌ WRONG: No Filtering or Semantic Analysis in Predicate

```csharp
// ❌ WRONG: No filtering - analyzes EVERYTHING
var candidates = context.SyntaxProvider.CreateSyntaxProvider(
    predicate: static (node, _) => true,  // Analyzes ALL nodes!
    transform: static (ctx, ct) => PerformSemanticAnalysis(ctx, ct)
);

// ❌ WRONG: Semantic analysis in predicate
var candidates = context.SyntaxProvider.CreateSyntaxProvider(
    predicate: (node, _) => {
        var symbol = semanticModel.GetSymbolInfo(node);  // VERY EXPENSIVE!
        return symbol.Symbol is IMethodSymbol;
    },
    transform: static (ctx, ct) => ExtractInfo(ctx, ct)
);
```

**Why is this wrong?**
- First example: Semantic analysis runs on EVERY syntax node (methods, properties, comments, whitespace, etc.)
- Second example: Semantic analysis in predicate means it runs on nodes that will be rejected
- Both cause 50-100x slower compilation

---

### Performance Impact

**Good predicate (syntactic filtering)**:
- 10,000 types → ~50-100ms
- Filters to ~100 viable candidates → Fast semantic analysis

**Bad predicate (no filtering or semantic in predicate)**:
- 10,000 types → ~5,000-10,000ms
- Semantic analysis on all 10,000 nodes → 100x slower!

**Real-world example**:
```
Good: Compilation in 200ms
Bad:  Compilation in 15,000ms (75x slower!)
```

---

### Good Syntactic Predicates

```csharp
// Classes with base types (receptors, interfaces, etc.)
predicate: static (node, _) => node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 }

// Records with base types (messages, value objects)
predicate: static (node, _) => node is RecordDeclarationSyntax { BaseList.Types.Count: > 0 }

// Classes with attributes
predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 }

// Method invocations: always narrow to the method names the transform handles. A bare
// `node is InvocationExpressionSyntax` admits every call in the consumer (#1649)
predicate: static (node, _) => node is InvocationExpressionSyntax {
    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SendAsync" or "PublishAsync" } }

// Properties with attributes
predicate: static (node, _) => node is PropertyDeclarationSyntax { AttributeLists.Count: > 0 }
```

**All of these**:
- Use simple type checks
- Access cheap properties
- Filter out 95%+ of nodes
- Take microseconds to execute

---

## Every Predicate Is a Named Candidate Method

### The Rule

> **A `CreateSyntaxProvider` predicate is a `public static bool Is…Candidate(SyntaxNode node)` method on the
> generator, and it admits no ordinary code.**

```csharp
/// <summary>Syntax predicate: admits a class with a base list.</summary>
/// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
    node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

var receptors = context.SyntaxProvider.CreateSyntaxProvider(
    predicate: static (node, _) => IsClassWithBaseListCandidate(node),
    transform: static (ctx, ct) => _extractReceptor(ctx, ct));
```

The predicate is passed as a method group or forwarded by exactly `static (node, _) => IsXCandidate(node)`; any
other lambda fails the build-cost tests. `ForAttributeWithMetadataName` pipelines are narrow by construction and
exempt.

### Why: the guard

`tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs`:

1. parses every generator source file and fails when a `CreateSyntaxProvider` predicate is not a named candidate
   method, so a new pipeline cannot escape the guard;
2. finds each candidate method on its `[Generator]` class by reflection; and
3. runs every one over 200 files of ordinary code (`OrdinaryCodeCorpus`: classes, records, structs, interfaces
   and enums with fields, properties and thousands of ordinary calls, lambdas and generic types, and no base list,
   attribute, partial modifier or nested type) and fails when any admits a node. A predicate that legitimately
   must admit some ordinary code goes in the test's commented exemption list, with the most it may admit and why;
   the list is empty today.

The predicate is called directly because counting a generator's tracked steps cannot see a broad predicate:
Roslyn does not record a transform result equal to the default value, so a transform that returns null for a
node it declines reads the same whether the predicate admitted the node or not. That is how a predicate that
admitted every member-access call (#1649) passed every build-cost check and cost a large consumer 60% of its
build.

### Narrowing without changing output

`SyntaxCandidates` (`Whizbang.Generators.Shared.Utilities`) holds the cheap checks:

| Check | Admits | Use when the transform needs |
|---|---|---|
| `MayHaveBaseTypes(type)` | a base list, or `partial` | an interface or base type (a type with no base list implements nothing) |
| `MayHaveAttributes(type)` | an attribute, or `partial` | an attribute on the type |
| `DeclaresAttributedProperty(type)` | an attributed property, indexer, event or positional parameter | an attribute on a property it declares |

A partial declaration always passes because another declaration of the same type, which the predicate cannot see,
may carry the base list or the attribute, and the transform binds the whole type from any of them; admitting it
keeps the output byte-identical even when a type's declarations are split.

---

## Value Type Records for Caching

### The Critical Pattern

**Incremental generator caching depends on VALUE EQUALITY**.

### ✅ CORRECT: Sealed Record with Value Equality

```csharp
internal sealed record ReceptorInfo(
    string ClassName,
    string MessageType,
    string ResponseType
);
```

**Why this works**:
- `record` types use **structural equality** (compare field values)
- Incremental generator compares cached data using equality
- If values match, generator skips re-generation
- Result: 0ms on incremental builds when nothing changed

---

### ❌ WRONG: Class with Reference Equality

```csharp
internal class ReceptorInfo {
    public string ClassName { get; set; }
    public string MessageType { get; set; }
    public string ResponseType { get; set; }
}
```

**Why this is wrong**:
- Classes use **reference equality** (compare object identity)
- Each compilation creates new instances
- New instances ≠ old instances (even if fields match)
- Cache ALWAYS invalidates
- Generator ALWAYS re-runs

---

### Performance Impact

**Record (value equality)**:
- First build: 100ms
- Incremental build (no changes): **0ms** ✅ (cached)
- Incremental build (changes): 100ms

**Class (reference equality)**:
- First build: 100ms
- Incremental build (no changes): **100ms** ❌ (never cached)
- Incremental build (changes): 100ms

**Result**: Classes add 50-200ms overhead to EVERY build, even when nothing changed.

---

### How Caching Works

```csharp
// Incremental generator caching relies on equality checks
var cached = previousCompilation.Get<ReceptorInfo>();
var current = currentCompilation.Get<ReceptorInfo>();

// With record (value equality):
if (cached == current) {
    // ✅ Values match - skip re-generation (0ms)
    return cached;
}

// With class (reference equality):
if (cached == current) {
    // ❌ Always false (different object instances)
    // Generator always re-runs (50-200ms overhead)
}
```

---

## Early Null Returns

### The Principle

> **Return `null` as soon as you know the node doesn't match**

Don't perform expensive operations on nodes that will ultimately be rejected.

### ✅ CORRECT: Early Null Returns

```csharp
private static ReceptorInfo? ExtractReceptorInfo(
    GeneratorSyntaxContext context,
    CancellationToken ct) {

  var classSymbol = context.SemanticModel.GetDeclaredSymbol(context.Node, ct);
  if (classSymbol is null) {
    return null;  // ✅ Early exit - no point continuing
  }

  var receptorInterface = classSymbol.AllInterfaces
      .FirstOrDefault(i => i.Name == "IReceptor");
  if (receptorInterface is null) {
    return null;  // ✅ Early exit - not a receptor
  }

  var typeArgs = receptorInterface.TypeArguments;
  if (typeArgs.Length != 2) {
    return null;  // ✅ Early exit - wrong type arguments
  }

  // Only reach here if we have a valid receptor
  return new ReceptorInfo(
      classSymbol.ToDisplayString(),
      typeArgs[0].ToDisplayString(),
      typeArgs[1].ToDisplayString()
  );
}
```

**Benefits**:
- Exits immediately when node doesn't match
- Avoids expensive operations on invalid nodes
- Clear, readable flow
- Performance: Only valid nodes pay full cost

---

### ❌ WRONG: No Early Returns

```csharp
private static ReceptorInfo? ExtractReceptorInfo(
    GeneratorSyntaxContext context,
    CancellationToken ct) {

  var classSymbol = context.SemanticModel.GetDeclaredSymbol(context.Node, ct);
  var receptorInterface = classSymbol?.AllInterfaces.FirstOrDefault(i => i.Name == "IReceptor");
  var typeArgs = receptorInterface?.TypeArguments;

  // Performs expensive operations even if classSymbol is null
  if (classSymbol is null || receptorInterface is null || typeArgs?.Length != 2) {
    return null;
  }

  return new ReceptorInfo(
      classSymbol.ToDisplayString(),
      typeArgs[0].ToDisplayString(),
      typeArgs[1].ToDisplayString()
  );
}
```

**Why this is worse**:
- Performs expensive operations even when they'll be discarded
- Less readable (complex conditional)
- Null-conditional operators (`?.`) hide the flow

---

## Static Methods Where Possible

### Why Static?

**Compiler can optimize better**:
- No closure allocations
- No `this` pointer passing
- Clear that method has no side effects
- JIT can inline more aggressively

### ✅ CORRECT: Static Methods

```csharp
var candidates = context.SyntaxProvider.CreateSyntaxProvider(
    // Static predicate
    predicate: static (node, _) => node is ClassDeclarationSyntax,

    // Static transform
    transform: static (ctx, ct) => ExtractInfo(ctx, ct)
);

// Static helper
private static ReceptorInfo? ExtractInfo(
    GeneratorSyntaxContext ctx,
    CancellationToken ct) {
  // No access to instance state
}
```

**Benefits**:
- No allocations for closures
- Compiler can optimize better
- Clear that methods are pure
- Faster execution

---

### ⚠️ ACCEPTABLE: Non-Static When Necessary

```csharp
// ⚠️ ACCEPTABLE: Non-static if you need generator state
public class MyGenerator : IIncrementalGenerator {
  private const string TARGET_ATTRIBUTE = "MyAttribute";

  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var candidates = context.SyntaxProvider.CreateSyntaxProvider(
        // Can't be static - needs TARGET_ATTRIBUTE constant
        predicate: (node, _) => HasAttribute(node, TARGET_ATTRIBUTE),
        transform: static (ctx, ct) => ExtractInfo(ctx, ct)
    );
  }

  private bool HasAttribute(SyntaxNode node, string attributeName) {
    // Needs instance access to constants or fields
  }
}
```

**When non-static is acceptable**:
- Need access to generator constants
- Need access to shared configuration
- Performance impact is minimal

**Rule**: Use `static` unless you have a clear reason not to.

---

## Keeping Output Cached Across Edits

### The Rule

> **An edit that changes nothing a generator reads must leave every output step Cached or Unchanged.**

A generator whose output regenerates on every keystroke costs the consumer in the IDE, on every incremental
build, and in every project that depends on the generated code. `tests/Whizbang.Generators.Tests/BuildCost/GeneratorCachingTests.cs`
runs every generator in the package over a consumer-shaped corpus, applies an unrelated edit (an ordinary
method body, a comment, a receptor body), and fails if any tracked output step is `New` or `Modified`.

Three things defeat caching. Each was found in this package and fixed (#1609).

### 1. Never combine `CompilationProvider` directly

Every edit produces a new `Compilation`, so anything combined with it re-runs and, because a `Compilation`
compares by reference, reaches the output as `Modified`.

```csharp
// ❌ WRONG: the output regenerates on every edit
var data = receptors.Collect().Combine(context.CompilationProvider);

// ✅ CORRECT: project the one fact you need to a value first
var assemblyName = context.CompilationProvider.Select(static (c, _) => c.AssemblyName);
var data = receptors.Collect().Combine(assemblyName);
```

When the output genuinely needs compilation-wide facts (the concrete subtypes of a polymorphic message, the
nested types of a message's properties, referenced-assembly versions), read them in a `Select` step that
returns a **value-equatable model**, and generate from the model:

```csharp
var facts = receptors.Collect()
    .Combine(context.CompilationProvider)
    .Select(static (data, _) => ReceptorCompilationFacts.From(data.Right, data.Left));
context.RegisterSourceOutput(receptors.Collect().Combine(facts), ...);
```

The `Select` still runs on every edit, but its result compares equal while the facts do, so the output step is
`Cached`. Never pass a `Compilation`, `ISymbol` or `SemanticModel` into `RegisterSourceOutput`.
`ReceptorDiscoveryGenerator` (`ReceptorCompilationFacts`), `MessageJsonContextGenerator` (`JsonContextAnalysis`)
and `MessageRegistryGenerator` (referenced Whizbang packages) are the worked examples.

### 2. Models hold no arrays, `ImmutableArray`, `List`, symbols or syntax

A `record` compares member by member, but an array, `ImmutableArray<T>` or `List<T>` member compares **by
reference**, so a model holding one is unequal to its predecessor on every run. A syntax provider's semantic
transform runs again against each new compilation, so a transform that returns such a model regenerates the
output even when the edited file is unrelated.

```csharp
// ❌ WRONG: never equal across runs
internal sealed record ReceptorInfo(string ClassName, string[] LifecycleStages);

// ✅ CORRECT: EquatableArray<T> compares by its elements
internal sealed record ReceptorInfo(string ClassName, EquatableArray<string> LifecycleStages);
```

`EquatableArray<T>` (`Whizbang.Generators.Shared.Utilities`) converts implicitly from `T[]`, is built by a
collection expression (`[.. items]`), and reads like an array (`Length`, indexer, `foreach`, LINQ), so code that
fills or reads a model rarely changes. It is a class, so a member that may be absent stays nullable
(`EquatableArray<string>? MemberDefaults`). The same applies to a transform's own return type: return
`EquatableArray<T>?`, not `T[]?` or `ImmutableArray<T>?`, when the result is `Collect()`ed.

A `Location` is acceptable only on the rare model that reports a diagnostic: it compares by syntax tree and
span, so it stays equal while its file is unchanged.

### 3. Prefer `ForAttributeWithMetadataName` when an attribute is the trigger

`ForAttributeWithMetadataName` finds its candidates from a per-tree index of attribute names that the
compiler keeps incrementally, so an edit re-scans only the edited tree, where a `CreateSyntaxProvider`
predicate is evaluated against the nodes of every changed tree by hand. Both still run their semantic transform
against the new compilation on every edit, so rule 2 applies to both: the transform's result must compare equal.
When the trigger is an attribute, use `ForAttributeWithMetadataName` (as the saga pipelines do). When it is an
interface or base type, `CreateSyntaxProvider` with a syntactic predicate is the only option.

### How to Diagnose

Run the driver with `new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true)`,
apply an edit, run again, and read `GetRunResult().Results[i].TrackedOutputSteps`. For a step that is `New` or
`Modified`, walk `step.Inputs` back to the first input that is not `Cached`/`Unchanged`; its output value's type
names the model that lacks value equality. `WithTrackingName("...")` on a step makes it appear in
`TrackedSteps` by name.

---

## Generated Code Must Not Scale One Type

### The Rule

A .NET type holds at most **65,535 methods**. Past that the assembly still compiles, but it fails to load at runtime
with `TypeLoadException` ("contains more methods than the current implementation allows"), so every host that loads
it crashes at startup. Generated code that emits members **per discovered type** into one class must therefore be
bounded, and the class to watch is often one the compiler creates: every non-capturing lambda in a class lands in
that class's single closure class `<>c`, whichever partial file it was written in.

#2840: `MessageJsonContext` emitted a getter and a `ShouldSerialize` lambda per envelope field for every message type.
A contracts assembly with 1,375 message types reached 61,332 methods in `MessageJsonContext/<>c`, and two new envelope
fields pushed it to 66,830. A 5,000-type synthetic set had 160,023.

#2859: `StreamIdExtractors` held an extractor, a Guid extractor and a writer per message type in one class, and the
per-type table's lambdas in its `<>c`, about three methods per message type, so it would have failed to load at roughly
21,700 message types; a 5,000-type set gave it 15,010 methods, and its dispatch methods, each checking every type
inline, overflowed a 1 MB stack. Its per-type members now live in `EventExtractorsN`, `CommandExtractorsN` and
`CompositeExtractorsN` nested classes of at most 512 message types, cut in order from the most-derived-first lists, and
each public method asks the classes in turn. A class answers with whether it knows the type, so a known type whose
answer is null or false stops the dispatch instead of falling through to a base type's class.

### How

1. **Write what is the same for every type once, as a generic method.** `MessageEnvelope<T>` metadata is built by one
   `CreateMessageEnvelope<TMessage>(options)`; its lambdas live in one generic closure class, so a new envelope field
   costs a constant number of methods, never one per message type.
2. **Share predicates as method groups.** `ShouldSerializeWhenNotNull`, `ShouldSerializeNever` and
   `ShouldSerializeWhenNotDefault<T>` are written once per context; a property assigns the method group instead of a
   lambda of its own.
3. **Spread what must be per type across nested classes of bounded size.** Each type's factories go into a
   `MessageTypeMetadataN` nested static class that takes types until a method budget (`METADATA_CLASS_METHOD_BUDGET`)
   is reached, so each class and its `<>c` stay small however many types the assembly carries.
4. **Dispatch per class, not in one method.** Each metadata class has a `TryCreate(type, context, options)` holding the
   type checks for its own types and their envelopes; `GetTypeInfoInternal` calls one per class. Checks written inline
   for every type made that one method's stack frame overflow a 1 MB thread stack (the Windows default) for 5,000 types.
5. **Mark every generated nested class `[CompilerGenerated]`.** Tools that scan IL tell a context's own code from a
   caller's by walking `DeclaringType` while the type is `[CompilerGenerated]` until they reach the
   `JsonSerializerContext`, as they did through the closure class; a plain nested class stops the walk.
6. **Name every framework type fully qualified.** The context is generated inside the consumer's namespace, so a
   consumer type with a framework type's simple name captures an unqualified reference (#2843). The generated context
   imports no framework namespace, so an unqualified name does not compile.

### Enforcement

`MessageJsonContextMethodLimitTests` compiles 5,000 synthetic message types, counts the `MethodDefinition` rows of
every `TypeDefinition` with `System.Reflection.Metadata`, and fails if any type reaches half the limit; it also pins
the generated methods one message type costs, so a per-message envelope accessor fails it. It also round-trips every envelope
on a 1 MB-stack thread and checks every nested type reads as a compiler-generated helper of the context.
`StreamIdExtractorsMethodLimitTests` does the same for the stream id extractors: it bounds every generated type of a
5,000-type set, shows the largest extractor class is the same size for 1,500 and 3,000 types, runs every message through
every public entry point on a 1 MB-stack thread, and checks the generated file does not depend on declaration order.
`MessageJsonContextQualifiedNameTests` walks the semantic model of the whole generated output and fails on any framework
type named without qualification, and compiles messages beside look-alike framework types. A generator that emits
per-type members into one class needs the same kind of test.

---

## Timing Benchmark

Timing is not a test (tests are deterministic), so it is a tool: `benchmarks/Whizbang.BuildCost.Benchmarks` builds a
large consumer in memory (1,000 features of messages, receptors and perspectives plus 3,000 files of ordinary code),
loads every generator package from its build output as a consumer's compiler does, and times each generator
(`GeneratorDriver.GetTimingInfo`) and each analyzer assembly (`CompilationWithAnalyzers` with
`logAnalyzerExecutionTime`), median of 5 runs after a warm-up. It checks them against `build-cost-thresholds.json`
and exits 1 when one is over; the advisory job "Build · Generator and analyzer timing" (`.github/workflows/build-cost-timing.yml`)
runs it and puts the table in the job summary. That job runs when a pull request or a develop push changes a
generator project, the repository's analyzers or the benchmark, weekly, and on demand, not on every CI run.

```bash
dotnet build -c Release benchmarks/Whizbang.BuildCost.Benchmarks
dotnet run -c Release --no-build --project benchmarks/Whizbang.BuildCost.Benchmarks -- --runs 5
```

A new generator needs a threshold in the file (`BuildCostThresholdsFileTests` fails without one). Thresholds start
generous and are tightened from CI data.

---

## Performance Impact Summary

### Good Practices vs. Bad Practices

| Practice | Good | Bad | Impact |
|----------|------|-----|--------|
| **Predicate Filtering** | Syntactic only | Semantic analysis | **100x slower** |
| **Cached Data** | Sealed record | Class | **Never caches** |
| **Transform Flow** | Early null returns | Complex conditionals | **Slower** |
| **Method Type** | Static | Non-static | **Allocations** |

---

### Real-World Performance

**Following ALL principles** (good):
```
First build: 200ms
Incremental build (no changes): 0ms ✅
Incremental build (receptor changed): 50ms
```

**Violating ALL principles** (bad):
```
First build: 15,000ms (75x slower!)
Incremental build (no changes): 5,000ms ❌ (never cached)
Incremental build (receptor changed): 10,000ms
```

**Violating ONE principle** (syntactic filtering):
```
First build: 5,000ms (25x slower)
Incremental build (no changes): 0ms (cached)
Incremental build (receptor changed): 5,000ms
```

---

## Checklist

Before claiming generator work complete:

- [ ] Predicate uses syntactic filtering only (no semantic analysis)
- [ ] Predicate is a `public static bool Is…Candidate(SyntaxNode)` method and `SyntaxCandidateGuardTests` passes (it admits no ordinary code)
- [ ] Info types are `sealed record` (not classes)
- [ ] Models and transform results hold `EquatableArray<T>`, never `T[]`, `ImmutableArray<T>`, `List<T>`, symbols or syntax
- [ ] `CompilationProvider` is projected with `Select` to a value before any `Combine`; no `Compilation` reaches `RegisterSourceOutput`
- [ ] Attribute-triggered pipelines use `ForAttributeWithMetadataName`
- [ ] `GeneratorCachingTests` passes (an unrelated edit regenerates nothing)
- [ ] Transform has early null returns
- [ ] Semantic operations pass `CancellationToken`
- [ ] Methods are `static` where possible
- [ ] Generated members that scale with discovered types are spread across bounded classes, and what is the same for every type is generic or shared, so no type (closure classes included) approaches 65,535 methods
- [ ] Tested incremental build performance (should be ~0ms when nothing changes)

---

## See Also

- [value-type-records.md](value-type-records.md) - Detailed info on sealed records for caching
- [common-pitfalls.md](common-pitfalls.md) - Common performance mistakes
- [architecture.md](architecture.md) - Why separate generators improve performance
- [quick-reference.md](quick-reference.md) - Performance checklist
