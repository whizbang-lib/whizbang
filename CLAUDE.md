# CLAUDE.md - Whizbang Library Repository

> **Quick Reference**: Essential standards and navigation to focused ai-docs. This is a .NET library implementing event-driven, CQRS, and event-sourced patterns with zero reflection and AOT compatibility.

---

## 🔒 NEVER name a client, consumer, or their infrastructure (CRITICAL)

Whizbang is a general-purpose library. **Never reference a specific client, consumer application,
tenant, person, or their environments — anywhere.** This is non-negotiable and applies to:

- **Code & comments** — no client/app/product names, no contributor names, no bespoke consumer
  patterns named after a consumer. Describe the *general* scenario instead ("a consumer service",
  "a downstream application", "a multi-schema consumer").
- **Tests** — no client names in test method/class names, `[Category(...)]` values, or seed/string
  literals (use generic values like `tenant-…`, `user-…`, `ConsumerScenario`).
- **Commit messages, PR titles & PR descriptions** — describe the framework-level symptom and fix,
  never "seen on <client>'s <service>" or "what lets <client> delete …".
- **Docs, scripts, plans** — no client names, no client repo paths (`~/src/<Client>`), no
  environment/slot/tenant identifiers.
- **Secrets** — never commit or mention client secrets, connection strings, tenant ids, hostnames,
  slot names, or deployment coordinates.

If a real-world case motivated the change, **generalize it**: capture the *behavior* (what the
framework does wrong/right and under what conditions), not *who* hit it or *where*. When in doubt,
leave the name out. This includes production-forensic notes: describe the failure mode, never the
environment (no deployment-slot names, incident dates, production stream/saga GUIDs, hostnames,
database names, or raw workload counts that identify a consumer's system).

---

## Releasing & Versioning

**Invoke the `release` skill** (`.claude/skills/release/SKILL.md`, also `/release`) for anything that
publishes, versions or tags: shipping a change, cutting a release, a beta or rc, shipping stable, a
hotfix, a stuck release run, or "when will this be on NuGet?". It maps the situation to the right
flow and its recovery, so nobody has to explain the process each time.

📖 **[`docs/RELEASING.md`](docs/RELEASING.md)** is the source of truth behind it: the supported flows
(alpha on develop, beta/rc from a release branch, stable on main, hotfixes by line), the recovery
table, how to read a run's stage and phase names, how the version is decided and kept identical
across **preview → publish → stamp → tag**, and the `nuget-publish` approval gate. Any change to a
release workflow, the version logic or the branch rules updates that document and the skill in the
same PR. `Directory.Build.props` is a **local placeholder**, never the source of truth.

---

## Gravity: the design principle behind every API

**Design so the path of least resistance is the correct design and architecture.** The core system forces you down
the right path: if you trip and fall, you fall toward the gravity.

- When the same correct behavior is needed in many places, **the core system owns it** through a pipeline, a
  registration or a generator. Never rely on every author remembering to call a shared helper: a helper still depends
  on the next author choosing it.
- **Back it with enforcement**: a test or an analyzer diagnostic (an error from the start) that fails when something
  bypasses the registration, so a new contributor cannot quietly opt out.
- **Make the safe behavior the default** for a consumer who configures nothing.
- When reviewing or proposing a change, ask what the easiest path produces. If the easy path is wrong, the API is wrong.

Worked example: workers are registered with the startup stage they start at, and the host starts them only then; a
worker contains no gate code, and a test fails when a hosted service has no stage (#1636). See the docs site,
`contributors/gravity`, and `ai-docs/code-standards.md#gravity`.

## Essential Standards

### Code Style

**ALWAYS run `dotnet format` after code changes** - Non-negotiable. Format before claiming completion.

**Async Naming Convention**:
```csharp
// ✅ CORRECT
public async Task ProcessMessageAsync(Message msg) { }
public async Task<Result> ExecuteAsync() { }

[Test]
public async Task MessageEnvelope_AddHop_AddsHopToListAsync() { }

// ❌ WRONG
public async Task ProcessMessage(Message msg) { }

[Test]
public async Task MessageEnvelope_AddHop_AddsHopToList() { }
```

**ALL async methods and test methods must end with "Async" suffix.**

### Commits are signed off (DCO)

Every commit is made with **`git commit -s`**, so it ends with `Signed-off-by: <the configured user.name> <user.email>`
after the other trailers. The required **Gate · DCO sign-off** check fails any pull request commit
without it (merges and bots excepted); see CONTRIBUTING.md, "Developer Certificate of Origin". A branch
that missed it is fixed with `git rebase --signoff origin/develop` and a force-push.

### Language — en-US

Write **American English** everywhere: code, comments, XML docs, commit messages, PR titles
and descriptions, markdown docs, and test names.

```
✅ behavior, serialize, initialize, analyze, canceled, color, catalog, center, license
❌ behaviour, serialise, initialise, analyse, cancelled, colour, catalogue, centre, licence
```

The public API is already en-US (`SerializationError`, `Whizbang.Core.Serialization`,
`MessageDiscardPolicy`), so British spellings in prose read as inconsistent against the very
identifiers they describe — and a mixed-dialect codebase makes grep and API naming unpredictable.

---

## Common Commands

```bash
# Build
dotnet clean && dotnet build

# Run tests (parallel execution)
dotnet test --max-parallel-test-modules 8
pwsh scripts/Run-Tests.ps1                    # Default: Ai mode, ALL tests (8000+)
pwsh scripts/Run-Tests.ps1 -Mode AiUnit       # Unit tests only (fast, ~5800 tests)
pwsh scripts/Run-Tests.ps1 -Mode AiComponent    # Component tests only (real workers, no infrastructure)
pwsh scripts/Run-Tests.ps1 -Mode AiIntegrations  # Integration tests only
pwsh scripts/Run-Tests.ps1 -Mode Unit         # Unit tests with verbose output
pwsh scripts/Run-Tests.ps1 -ProjectFilter "EFCore.Postgres"
pwsh scripts/Run-Tests.ps1 -TestFilter "ProcessWorkBatchAsync"

# Run specific test project
cd tests/Whizbang.Core.Tests && dotnet run

# Run specific test using treenode-filter
# Syntax: /<Assembly>/<Namespace>/<ClassName>/<TestMethodName>
cd tests/Whizbang.Core.Tests && dotnet run -- --treenode-filter "/Whizbang.Core.Tests/Whizbang.Core.Tests/DispatcherTests/Dispatch_SendsMessageToCorrectReceptorAsync"

# Filter by wildcards (all tests in a class)
dotnet run -- --treenode-filter "/Whizbang.Core.Tests/Whizbang.Core.Tests/DispatcherTests/*"

# Filter by category attribute
dotnet run -- --treenode-filter "/*/*/*/*[Category=Integration]"

# Format code (MANDATORY before commit)
dotnet format

# Full cycle
dotnet clean && dotnet build && dotnet test --max-parallel-test-modules 8 && dotnet format

# PR readiness scripts (consistent -Mode, -OutputFormat, -LogFile params)
pwsh scripts/Run-PR.ps1                          # Full send: prepare + create PR + monitor CI
pwsh scripts/Run-PR.ps1 -Action Prepare -Mode Ai # Local checks only (sparse output)
pwsh scripts/Run-PR.ps1 -Action Monitor           # Monitor existing PR CI checks
pwsh scripts/Run-PR.ps1 -Action Create -Draft      # Create draft PR (gitflow-aware)
pwsh scripts/Run-Sonar.ps1 -Mode Ai               # SonarCloud analysis with AI output
pwsh scripts/Run-Tests.ps1 -Mode AiUnit -Coverage -OutputFormat Json  # JSON result + coverage
```

📖 **Read**: `docs/TEST-FILTERING.md` for test filtering examples and syntax

---

## Project Structure

```
src/
├── Whizbang.Core/              # Core types, interfaces, observability
├── Whizbang.Generators/        # Source generators (Roslyn)
└── Whizbang.Testing/           # Testing utilities (future)

tests/
├── Whizbang.Core.Tests/        # Unit tests
├── Whizbang.Core.Unit.*.Tests/ # Unit tests of Core, split by area (#2392)
├── Whizbang.Policies.Tests/    # Policy system tests
└── Whizbang.Observability.Tests/

plans/                          # Feature planning documents
ai-docs/                        # Focused topic documentation (12 files)
.claude/commands/               # Slash commands (11 commands)
```

---

## Technology Stack

- **.NET 11 SDK** - Library projects (`src/`) always target `net10.0` (LTS) and `net11.0`, so every package carries both; tests, samples and tools target `net11.0` day to day and both in a release build (see `docs/RELEASING.md`, "Target frameworks")
- **TUnit 1.2.11+** - Source-generated testing with Microsoft.Testing.Platform
- **TUnit.Assertions** - Native fluent assertions
- **Rocks 9.3.0+** - Source-generated mocking for AOT compatibility
- **Vogen** - Source-generated value objects
- **Microsoft.Testing.Platform 2.0+** - Native test runner

**Important**: .NET 10 fully supports `dotnet test` with parallel execution. Use `--max-parallel-test-modules` for concurrent test project execution.

---

## When to Read ai-docs/

### 📖 **[README.md](ai-docs/README.md)** - Start here
Navigation hub with scenario-based guidance. **Read this first** when unsure which doc to read.

### 📖 **[tdd-strict.md](ai-docs/tdd-strict.md)** - MANDATORY
**Read when**:
- Starting new feature implementation
- Writing tests for the first time
- Need RED/GREEN/REFACTOR cycle guidance

### 📖 **[mutation-testing.md](ai-docs/mutation-testing.md)**
**Read when**: running or interpreting Stryker.NET mutation tests, or adding mutation
testing to a project. Mutation testing verifies tests actually catch bugs (kills mutants),
complementing line coverage. Run via `/whizbang mutate` or scripts/mutation/run-mutation-tests.ps1.

**Invoke the `testing` skill** (`.claude/skills/testing/SKILL.md`) before writing, moving or fixing a
test: it decides whether the test is Unit, Component or Integration, and how to make it deterministic.

**Invoke the `pr-review` skill** (`.claude/skills/pr-review/SKILL.md`) to review a pull request or to
check a branch before opening one: it drafts comments into the reviewer's pending review and never submits.

### 📖 **[testing-tunit.md](ai-docs/testing-tunit.md)** - CRITICAL
**Read when**:
- Writing or debugging tests
- Using TUnit CLI, Rocks mocking, or Bogus
- Getting test failures or unexpected behavior
- Need assertion patterns

**Why critical**: Prevents common TUnit and Rocks mistakes that waste hours.

### 📖 **[coverage-exclusions.md](ai-docs/coverage-exclusions.md)**
**Read when**:
- A line is uncovered and no test seems able to reach it
- About to add `[ExcludeFromCodeCoverage]`
- Deciding whether a red line is a gap or a deliberate decision

**Why it matters**: the attribute is member-level, so applying it to a method that
has any tested behavior suppresses real coverage. The target is a **literal 100%** of
new code — lines *and* branches, since a fully executed line can still carry a condition
nobody took; the PR gate counts uncovered new lines and uncovered new hand-written branches
(compiler-generated ones are excluded, and the file defines which is which). The slack is not in
the number; it is in the rare, justified, member-level exclusion, and the file gives the
decision procedure and worked examples.

### 📖 **[flaky-tests.md](ai-docs/flaky-tests.md)** - CRITICAL for worker tests
**Read when**:
- A test passes locally but fails on CI, or fails in milliseconds rather than at a timeout
- Writing or changing any test that starts a `BackgroundService`
- Tempted to fix a flake by widening a timeout

**Why critical**: Pattern 7 documents the .NET 10 `BackgroundService` change — `StartAsync`
returning proves only that the worker was *scheduled*, and awaiting the task it returns is a
no-op. 314 tests in this repo were found passing without running the code they named, and one
production hang was hiding behind them. Fix the cause; never widen a timeout.

### 📖 **AI-agent guide** (docs site: `contributors/ai-agent-guide`)
**Read when**: starting agent-driven test or coverage work in this repository.

Reachable through the `whizbang-docs` MCP server (`mcp__whizbang-docs__search-docs`) or at
`whizbang-lib.github.io/src/assets/docs/contributors/ai-agent-guide.md`. Covers the four shapes of
test that pass without testing anything, how to measure coverage truthfully (CI artifacts, not
local runs; the collector failure modes that look like success), the detector discipline that
avoids both over- and under-reporting, and changes that were investigated and correctly *not* made.

### 📖 **[schema-initialization-connections.md](ai-docs/schema-initialization-connections.md)** - CRITICAL
**Read when**:
- Touching schema initialization, the perspective schema pass, or the SQL it emits
- Anything needs a connection of its own (out-of-band DDL, VACUUM, a rewrite)
- A statement depends on an earlier statement's **committed** effect
- Deciding what an instance does when it does **not** win the schema lock

**Why critical**: three traps, two of which shipped once and each passed every local test first.
Ordering statements inside one transaction does not make an index see a rewrite that has not
committed, and a rollback then undoes the rewrite so no retry can ever get further. There is almost
never a connection string to open a second connection from, because Npgsql redacts the password and
the turnkey registration configures the context with a data source. And a failed try-lock says only
"not yours": it cannot tell a working migrator from a dead one, the two call for opposite behavior,
and `pg_locks` answers it only if the 64-bit key is reassembled from both halves. One answer exists
for each; the file says which, and why a green test suite proves none of them.

### 📖 **[perspective-stored-forms.md](ai-docs/perspective-stored-forms.md)** - CRITICAL
**Read when**:
- Touching how a perspective document stores or reads a date, time, duration or identifier
- Touching the persistence serialization profile, `CanonicalTemporalConvention`, the JSON
  reader/writers, `CanonicalTemporalRewrite`, or the perspective worker's failure path
- Reading a "cannot read its stored document" error or a `temporal_form_fallbacks` count

**Why critical**: a perspective document has two writers and two readers, and a row one path wrote
that the other could not read stopped a feature in a deployed service. The file records the one
rule (one unit, microseconds), why nothing per property may be generated, what the ledger and the
rewrite do, and the two failure-path defects found underneath, one of them fixed and one deferred.

### 📖 **[load-under-bulk-import.md](ai-docs/load-under-bulk-import.md)** - CRITICAL
**Read when**:
- Touching `claim_work`, the housekeeping gate, `ServiceBacklog`, the commit-order stamper,
  `SchemaBootstrapPhase`, or a store-backed poll source
- Investigating database CPU or a backlog that grows under load
- Measuring anything with `pg_stat_statements` or `pg_stat_user_tables`

**Why critical**: a bulk load pegged a shared database server with every document index in place,
and each cause was a rule the code did not state: the poll priced itself by the backlog, the sweep
measured settledness on one table of four, the stamper sorted before it checked, the bootstrap ran
DDL it did not need. The file records the measurements, the rules, and the way to measure that does
not mislead (snapshot and diff; sample sessions; a thrashing statement cache hides the heaviest work).

### 📖 **[quiet-when-idle.md](ai-docs/quiet-when-idle.md)** - CRITICAL
**Read when**:
- Touching when the claim loop polls, the drain linger, the doorbell hold-back or the pull sources
- Touching when an integrity checkpoint is sent, or what an integrity audit reads
- An idle service is busy, or someone proposes polling or auditing less to save CPU

**Why critical**: these three parts are one system, and the obvious savings in it are wrong. The file records the
owner's rules (a saved message is noticed within about a second; the linger outlasts the hold-back on purpose), how each
defect stayed hidden, and the ideas that were considered and rejected, with the reasons.

### 📖 **[type-naming.md](ai-docs/type-naming.md)** - CRITICAL
**Read when**:
- Writing or comparing a type name that is a key (`clr_type_name`, `event_type`, perspective names, registry JSON)
- Touching a generator that renders a type name, or runtime code that reads `Type.FullName`
- Matching a persisted type name against a registered one

**Why critical**: one helper per form on each side (`TypeNameUtilities` in generators,
`TypeNameFormatter` and `EventTypeMatchingHelper` at runtime); a local rendering has silently
broken row retention, routing, and registry lookups more than once.

### 📖 **[efcore-10-usage.md](ai-docs/efcore-10-usage.md)**
**Read when**:
- Working with EF Core 10
- Using PostgreSQL JsonB or UUIDv7
- Implementing DbContext or migrations
- Working with complex types or owned entities

### 📖 **[aot-requirements.md](ai-docs/aot-requirements.md)**
**Read when**:
- Working on Whizbang.Core (zero reflection required)
- Working on Whizbang.Generators (Roslyn, reflection allowed)
- Getting AOT warnings or errors
- Adding JSON serialization

**Key point**: Different rules for different projects - Core = zero reflection, Generators = reflection allowed.

### 📖 **[documentation-maintenance.md](ai-docs/documentation-maintenance.md)** - CRITICAL
**Read when**:
- Changing ANY public API in Core, Generators, or Testing projects
- Adding, renaming, or removing public types/methods
- Before making documentation changes

**Why critical**: Ensures docs stay synchronized with code. ALWAYS ask "What version are you working on?" before API changes.

### 📖 **[boy-scout-rule.md](ai-docs/boy-scout-rule.md)**
**Read when**:
- Before claiming completion
- Touching existing code
- Seeing small issues nearby

**Philosophy**: Leave code better than you found it.

### 📖 **[code-standards.md](ai-docs/code-standards.md)**
**Read when**:
- Unsure about formatting or naming
- Need XML documentation guidance
- Getting dotnet format warnings

### 📖 **[sample-projects.md](ai-docs/sample-projects.md)**
**Read when**:
- Working on sample applications
- Need dogfooding guidance
- Creating example code

### 📖 **[script-standards.md](ai-docs/script-standards.md)**
**Read when**:
- Writing or modifying PowerShell scripts
- Creating build automation
- Need PowerShell Core patterns

### 📖 **[efcore-aot-support.md](ai-docs/efcore-aot-support.md)**
**Read when**:
- Implementing EF Core with AOT
- Need compiled model guidance
- Working on NativeAOT compatibility

---

## When to Read Source Generator Docs

**Location**: `src/Whizbang.Generators/ai-docs/` (11 focused files)

### 📖 **[README.md](src/Whizbang.Generators/ai-docs/README.md)**
Start here for generator navigation and scenario-based guidance.

### 📖 **[quick-reference.md](src/Whizbang.Generators/ai-docs/quick-reference.md)**
**Read when**:
- Starting new source generator
- Need complete working example
- Forgot generator structure

### 📖 **[performance-principles.md](src/Whizbang.Generators/ai-docs/performance-principles.md)** - CRITICAL
**Read when**:
- Writing or optimizing source generators
- Getting slow build times
- Need syntactic filtering patterns

**Why critical**: 50-200ms difference from following best practices (sealed records, value types, syntactic filtering).

### 📖 **[value-type-records.md](src/Whizbang.Generators/ai-docs/value-type-records.md)**
**Read when**: Need to understand why generator data models use `sealed record` pattern.

### 📖 **[common-pitfalls.md](src/Whizbang.Generators/ai-docs/common-pitfalls.md)**
**Read when**:
- Debugging generator issues
- Generator not producing output
- Getting compilation errors from generated code

**Covers**: Seven major mistakes to avoid.

📖 **Refer to**: `src/Whizbang.Generators/ai-docs/README.md` for complete generator documentation list.

---

## Slash Commands (`.claude/commands/`)

Quick workflows via `/command-name`:

**Testing**:
- `/test` - Run all tests
- `/coverage` - Run tests with coverage

**Code Quality**:
- `/format` - Run dotnet format (MANDATORY before commit)
- `/release-check` - Full release checklist
- `/pr-health <n>` - Watch a PR's checks, read the Sonar gate and findings, list uncovered new lines (100% on new code is the standard), fix, repeat

**Context Loading**:
- `/context-tdd` - Load TDD documentation
- `/context-generators` - Load generator documentation
- `/context-testing` - Load testing documentation
- `/context-efcore` - Load EF Core documentation
- `/context-aot` - Load AOT requirements
- `/context-boy-scout` - Load boy scout rule
- `/context-scripts` - Load script standards

---

## Code-Docs Linking

**All public APIs** should have `<docs>` XML tags linking to documentation:

```csharp
/// <summary>
/// Dispatches messages to appropriate handlers
/// </summary>
/// <docs>core-concepts/dispatcher</docs>
public interface IDispatcher {
  // ...
}
```

**Workflow**:
1. Add `<docs>` tags to public types in Core, Generators, Testing projects
2. Regenerate mapping: `cd ../whizbang-lib.github.io && node src/scripts/generate-code-docs-map.mjs`
3. Validate: `mcp__whizbang-docs__validate-doc-links()`

**MCP Tools**:
- `mcp__whizbang-docs__get-code-location` - Find code for a doc concept
- `mcp__whizbang-docs__get-related-docs` - Find docs for a symbol
- `mcp__whizbang-docs__validate-doc-links` - Validate all links

📖 **Read**:
- `ai-docs/documentation-maintenance.md` - Complete workflow with version awareness
- `../whizbang-lib.github.io/CONTRIBUTING.md#mcp-server-setup-optional-for-ai-assisted-development` - MCP setup instructions

---

## Code-Tests Linking

**Convention-based linking** between code and tests (e.g., `DispatcherTests` → `Dispatcher`).

**Optional `<tests>` tags** for complex cases:
```csharp
/// <tests>tests/Whizbang.Core.Tests/DispatcherTests.cs:Dispatch_SendsMessageToCorrectReceptorAsync</tests>
public void Dispatch<TMessage>(TMessage message) where TMessage : IMessage {
  // ...
}
```

**Workflow**:
1. Follow naming convention: `ClassNameTests` tests `ClassName`
2. Regenerate mapping: `cd ../whizbang-lib.github.io && node src/scripts/generate-code-tests-map.mjs`
3. Query coverage: `mcp__whizbang-docs__get-coverage-stats()`

**MCP Tools**:
- `mcp__whizbang-docs__get-tests-for-code` - Find tests for code
- `mcp__whizbang-docs__get-code-for-test` - Find code tested by test
- `mcp__whizbang-docs__validate-test-links` - Validate test links
- `mcp__whizbang-docs__get-coverage-stats` - Get coverage statistics

**Note**: MCP tools require setup. See `../whizbang-lib.github.io/CONTRIBUTING.md#mcp-server-setup-optional-for-ai-assisted-development` for configuration instructions.

---

## Key Principles

1. **Zero Reflection** - Everything via source generators (except Generators project itself)
2. **AOT Compatible** - Native AOT from day one
3. **Type Safe** - Compile-time safety everywhere
4. **Test Driven** - Tests define behavior, implementation follows (RED/GREEN/REFACTOR)
5. **Documentation First** - Never implement before documenting

---

## Cross-Repository Context

**Workspace CLAUDE.md**: `../CLAUDE.md` - Navigation between repos
**Documentation Repo**: `../whizbang-lib.github.io/` - Living specifications
**VSCode Extension**: `../whizbang-vscode/` - IDE integration

📖 **Read workspace CLAUDE.md** when working across multiple repositories.

---

## Notes

- This is a **library**, not an application
- XML documentation required for all public APIs
- Add `<docs>` tags to public APIs for bidirectional navigation
- Update docs when changing public APIs (see ai-docs/documentation-maintenance.md)
- ai-docs/ contains focused, single-topic documentation
- Slash commands provide quick context loading
- This file is intentionally concise - detailed guidance lives in ai-docs/
