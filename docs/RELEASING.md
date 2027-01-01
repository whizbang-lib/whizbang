# Releasing & Versioning

> **Audience:** both humans and AI sessions. This is the single source of truth for how Whizbang
> decides a version, publishes packages, and keeps GitVersion in lock-step. If you touch anything in
> `.github/workflows/*version*`, `release.yml`, `start-release.yml`, `ci.yml`, or `nuget-*.yml`,
> update this document in the same PR.

## TL;DR

- **Three channels, one per gitflow branch.** `develop` publishes **alpha** automatically on every
  merge. An open `release/vX.Y.Z` branch publishes **beta** and **rc** when asked. `main` publishes
  **stable** when the release PR merges. Hotfixes are release branches too.
- **Nothing publishes past the PR gate: 100% coverage of new lines and zero Sonar findings.** That
  gate runs only on pull-request events, so every publish path requires a commit whose PR gate
  passed: develop merges and release PRs by merging, betas and rcs by the open release PR's gate on
  exactly that commit, an older-line hotfix by the fix PR merged into its branch
  (`.github/actions/require-pr-gate`).
- **Every published package is the tested build, or verified equivalent to it.** Nothing is rebuilt to
  publish: stable promotes the release branch's own packages, and a beta or rc repacks the release
  branch's binaries at the prerelease version (byte-identical DLLs). A release branch always runs its
  own full matrix, so its packages are the literally tested bytes: develop builds and tests `net11.0`
  only, while a release branch builds, tests and packs `net10.0` and `net11.0` (see
  [Target frameworks](#target-frameworks)), so develop's run never tested what a release ships.
- **One number, everywhere.** The version that is *published* to nuget.org equals what is *stamped*
  into the `.nupkg` and *tagged* in git (`vX.Y.Z`). If they differ, it's a bug. The release PR's
  preview equals it too unless betas or rcs were published from the branch: those roll the stable up
  (next point), and the run summaries print the final number.
- **A stable release rolls up its prereleases** (#2136). Its version is the base plus, for each
  prerelease label published since the last stable (alpha, beta, rc or any label), that label's latest
  number, added to the minor: `0.2627.0-alpha.674` ships as `0.3301.0`, and with `beta.5` and `rc.3`
  as `0.3309.0`. See [Version rollup](#version-rollup).
- **The git tag is the source of truth for "what version are we at."** GitVersion derives the next
  version from the **highest repo-wide tag**, so every publish except the develop alphas creates a tag.
- **`Directory.Build.props` is a *local dev placeholder*.** The pipeline stamps the real version at
  build time and never reads it from that file (except as a last-ditch fallback if GitVersion fails).
- **Publishing to nuget.org waits for your approval** (the `nuget-publish` environment), unless the
  repository variable `PUBLISH_WITHOUT_APPROVAL` is `true`.
- **Only reviewed code publishes.** The publish environments admit runs from `develop`, `main` and
  `release/**` only, and each of those takes changes through a pull request with the CI gate. A
  published `v*` tag cannot be moved or deleted.
- **Changelog entries are fragments, gathered at the cut** (#2168). A pull request into `develop` adds
  `changelog.d/<issue>.md` instead of editing `CHANGELOG.md`; Start Release turns every fragment, plus
  anything left under `[Unreleased]`, into the version's section in the version bump commit. See
  [The changelog](#the-changelog).
- **Claude sessions follow the `release` skill** (`.claude/skills/release/SKILL.md`), which maps any
  situation to the flow below and its recovery. Keep it in step with this document.

---

## Supported flows

These are the flows the pipeline intentionally supports. Anything not listed is unsupported, and
the enforcement points named in the last column refuse it.

| # | I want to… | Do this | What runs | Enforced by |
|---|---|---|---|---|
| F1 | Ship a change | PR from `feat/*`, `fix/*`, `test/*`, `ci/*`, … into `develop`; merge through the queue | CI (1 pre-merge, 2 merge queue, 3 post-merge); develop publishes the changed packages as **`0.Y.0-alpha.N`** | gitflow check; `develop` ruleset |
| F2 | Cut a release | Actions → **Start Release** from `develop`, `release_type: auto` | Rolls up the cut commit's alpha number into `X.Y.Z` ([Version rollup](#version-rollup)); gathers the `changelog.d/` fragments into `CHANGELOG.md` ([The changelog](#the-changelog)); creates `release/vX.Y.Z` and the PR `chore(release): vX.Y.Z` into `main`; CI 4 release candidate runs the full matrix on both target frameworks (it never reuses develop's results, which cover `net11.0` only) | one release in flight; branch must not exist |
| F3 | Publish a **beta** or **rc** | Actions → **Release Prerelease**, "Use workflow from" = the release branch, pick `beta` or `rc` | Repacks the branch head's tested build as **`X.Y.Z-beta.N`** / **`-rc.N`**, publishes, tags it on the branch. Nothing merges | release branch only; the open release PR's head is this commit and its coverage/Sonar gate passed on it; green CI; no beta after rc; not after stable |
| F4 | Fix something in an open release | PR from `fix/*` (or `bugfix/*`, `hotfix/*`) into `release/vX.Y.Z` | The branch re-tests; publish the next beta or rc when ready (F3); the fix reaches develop after release (F5) | gitflow check |
| F5 | Ship the **stable** release | Merge the release PR (merge commit) and approve `nuget-publish` | Promotes the release branch's tested packages as **`X.Y.Z`** (or, when betas or rcs rolled the number up, repacks the same tested build at the rolled-up version), tags `main`, syncs `main` back to `develop` by PR; CI 5 released reuses the release branch's results | release PR must come from `release/vX.Y.Z` with its own stable number; tested tree must equal the tagged tree |
| F6 | Abandon a release | Close the release PR, delete the branch | Nothing publishes. A re-cut with `auto` reuses the same number if betas or rcs already shipped for it | — |
| F7 | Hotfix the **current** line | Branch `release/vX.Y.(Z+1)` from tag `vX.Y.Z` and push it; put the fix on `fix/*` and PR it **into** `release/vX.Y.(Z+1)` | The push run opens the release PR into `main` itself; continue with F3/F5 | release guard; `release/**` ruleset: a direct push is refused |
| F8 | Patch an **older** line | Branch `release/vA.B.(C+1)` from tag `vA.B.C` and push it; put the fix on `fix/*` and PR it **into** `release/vA.B.(C+1)` | Merging the fix PR publishes **`A.B.(C+1)`**, then opens a develop-only back-merge PR; never touches `main` | release guard: a direct push is refused; the fix PR's coverage/Sonar gate must have passed |
| F9 | Recover a stuck release | See [Recovery](#recovery) | — | — |

**Deliberately unsupported:** a deliberate `alpha` cut (alpha is develop's channel; the first
complete prerelease is `beta.1`); a release branch with a label in its name
(`release/vX.Y.Z-beta.1`); any PR into `main` from a branch other than `release/v*`; `hotfix/*` into
`main`; squash-merging a release PR (the release path and CI 5 read the merge commit's parents);
`release_type: manual` except for recovery.

### Channel map

| Branch | Channel | Version | Complete? | Tagged? |
|---|---|---|---|---|
| `develop` | alpha | `0.Y.0-alpha.N` (N = commit height) | **changed packages only** | no |
| `release/vX.Y.Z` | beta, rc | `X.Y.Z-beta.N`, `X.Y.Z-rc.N` | all packages | yes, on the release branch |
| `main` | stable | `X.Y.Z` | all packages | yes, on `main` |
| `release/vA.B.C` (older line) | hotfix | `A.B.C` | all packages | yes, on the hotfix branch |

Precedence within one number falls out of the labels: `alpha.N < beta.N < rc.N < stable`. Develop
alphas are **partial by design**: each publishes only the packages whose content changed, so no
single alpha is a consumable set. Hand consumers a beta or later.

---

## Reading a run

**The run name says where a change is in its life.** Numbered so they sort in order:

| Run name | Event |
|---|---|
| `CI · 1 pre-merge · PR #N · branch` | a pull request |
| `CI · 2 merge queue` | the queue's prospective merge |
| `CI · 3 post-merge · develop (alpha)` | a merge landing on develop (publishes the alpha) |
| `CI · 4 release candidate · release/vX.Y.Z` | a push to a release branch |
| `CI · 5 released · main` | a release merge landing on main (records the main-line analysis) |
| `Release · cut · auto` | Start Release |
| `Release · 4 prerelease · beta · release/vX.Y.Z` | Release Prerelease |
| `Release · 6 publish stable · release/vX.Y.Z` | the release PR merged |

**The job name says what phase a job is in:** `Plan` (decide what runs), `Build`, `Test`,
`Analyze`, `Gate` (the merge-blocking verdicts), `Publish`, `Merge back`, `Report`, `Notify`. A job
from a reusable workflow shows as `Phase · Subject / Action`, e.g. `Test · Unit / Run suite`,
`Build · Compile / Compile and hash`, `Analyze · Quality / Sonar and coverage`. A **skipped**
reusable job shows only its parent name (`Test · Unit`), which is how a yielded suite reads.

The required checks are `Gate · CI result` on `develop`, and `Gate · CI result` plus SonarCloud's
own `SonarCloud Code Analysis` on `main`. No suite is required by name, so suites can be renamed,
sharded or reused without a ruleset change.

**What the gate proves.** `Gate · CI result` passes only when every suite ran green in this run, or
was skipped on a path that proves the same tree was tested green elsewhere. Any failed or canceled
job fails it on every path; in the merge queue a small gate whose runner never reached GitHub is checked
again on a second runner, and the verdict that run reaches counts (#3487). The rules are `.github/scripts/Test-CiResult.ps1`, tested by
`Test · Pipeline scripts`:

| Path | When | Evidence the gate requires |
|---|---|---|
| yielded | a release PR, or the main push after one (`release-pr`) | the yielded-to run's own `Gate · CI result` ends green (the gate waits for it, up to 90 minutes), and Quality is green here |
| fast-forward | a queue run over a tree its PR run covered (`ff-validated`) | `ff-validated` succeeded (it already required the PR run green, Quality included) |
| reused | a develop push (`queue-validated`) | `Build · Verify rebuild matches the tested build` and `Report · Republish the tested run's coverage` green, plus `Build · Compile` unless the change detector found no code (a docs-only merge builds nothing) |
| docs-only | a push or PR whose change detector found only inert paths | `Plan · Detect changes` succeeded and said so |
| pr-fast | a pull request into `develop` (#2070) | `Build · Compile`, `Build · Analyzers`, `Test · Unit` and `Test · Component` green, and `Test · Native AOT` when the change reaches it (below); the integration suites, Quality and pack run in the merge queue and may be skipped here |

**The native AOT host is required when the change reaches it** (#3121). `Test · Native AOT` publishes
`tests/Whizbang.NativeAot.Integration.Tests` as a native executable and runs it against PostgreSQL. `Plan · Detect
changes` answers `native-aot` from `.github/native-aot-paths.txt`: when no changed file is listed there, the job is
skipped and the gate counts the skip as a pass, so an unrelated change is not held up; when one is (and in the merge
queue, on a dispatch, on a release-branch push, or when the diff cannot be read), it must be green. A failed run fails
the gate on every path. The hotfix publish requires it too, and a failed run stops the alpha publish. `Test · Native
AOT GraphQL` (#3142) follows the same rules with its own answer, `native-aot-graphql`, from
`.github/native-aot-graphql-paths.txt`.

**A release-branch push always builds and packs** (#1208). Its run is the one the stable publish
promotes packages from and the release PR takes coverage from, so `Plan · Detect changes` treats every
`release/v*` push as code, and the gate fails a release-branch push whose `Build · Compile` or
`Build · Pack` did not succeed, on every path. Before this, a fix merged into the branch that changed
nothing (a second PR for the same fix) took the docs-only shape: the run reused the tested results,
built and packed nothing, and left the release PR's Quality with no coverage and the publish with no
packages.
| tested here | everything else | build, `Build · Analyzers`, all six suites and Quality green, and `Test · Native AOT` when the change reaches it (below); **a skip fails** (Quality may skip only on a Dependabot PR). In the merge queue, Quality is `Analyze · Quality (queue)`, one leg per pull request in the group |

**Each change is tested once** (#2070). A pull request into `develop` runs the fast gates: formatting,
`Build · Compile`, `Build · Analyzers`, the unit and component suites, and the review and pull-request
gates. The integration suites, Quality (coverage and Sonar), pack and the no-op rebuild check run once,
in the merge queue, which builds groups of queued pull requests together. `Plan · Pull requests in this
queue group` lists the group (the queue's merge commits on its base), the linked-issue, pipeline-owner
and pull-request-type gates check each of them, and `Analyze · Quality (queue)` runs one leg per pull
request: the group is built and scanned once, and each leg reports the scan to SonarCloud under its own
pull request's key, posts the PR quality gate comment on its pull request with the findings in the files
that pull request changed (plus the library-wide gap), and fails on them, which fails the run and drops
the group from the queue. The develop push then reuses the queue's results (`queue-validated`). A pull
request into `main` or a release branch has no queue and keeps the full matrix, so the release paths and
`require-pr-gate` are unchanged. Escape hatch: `PR_RUN_FULL_MATRIX=true` runs the full matrix on pull
requests into `develop` too.

**Analyzers run once, beside the suites** (#2068). `Build · Compile` builds with the analyzers off, so
the suites start as soon as the code compiles, and `Build · Analyzers` builds the same solution with
every analyzer on and warnings as errors, wherever Compile runs, Dependabot pull requests included.
The one place it does not run is a push that reuses an already-tested run: that run's gate, which
required this job, went green on the same tree and SDK. Both publishes require it.

Chaining is safe because each link is a gate: a release PR's gate reads the release-branch run's
gate, which itself required verified reuse or its own suites. Before this, the gate accepted any
skip, and a release PR reached `main` with no suite result anywhere (#905).

---

## Branching model (gitflow)

| Branch | Cut from | Merges to | Publishes |
|---|---|---|---|
| `feat/*`, `fix/*`, `test/*`, `ci/*`, `docs/*`, `perf/*`, `chore/*`, `refactor/*`, `plan/*`, `build/*`, `style/*`, `bugfix/*`, `hotfix/*`, `dependabot/*` | `develop` | `develop` | nothing (pre-merge CI) |
| `fix/*`, `bugfix/*`, `hotfix/*` | a release branch | that `release/vX.Y.Z` | nothing (the release branch re-tests) |
| `develop` | — | — (release branches are cut from it) | alpha |
| `release/vX.Y.Z` | `develop` (Start Release) or a tag (hotfix) | `main` | beta, rc (on request); older-line hotfix |
| `main` | — | — | stable |
| `sync/*` | `main` or a hotfix commit (automated) | `develop` | nothing |

Everything else is refused by the gitflow check (`Gate · Gitflow branch direction`).

```mermaid
gitGraph
   commit
   branch develop
   checkout develop
   commit id: "feat A (alpha.1)"
   commit id: "feat B (alpha.2)"
   branch release/v0.2.0
   checkout release/v0.2.0
   commit id: "cut" tag: "v0.2.0-beta.1"
   commit id: "fix" tag: "v0.2.0-rc.1"
   checkout main
   merge release/v0.2.0 tag: "v0.2.0"
   checkout develop
   commit id: "feat C (next minor alpha)"
   merge main id: "sync (if needed)"
```

**Key nuance: `main` and `develop` deliberately diverge.** The release branch carries a version bump
in `Directory.Build.props` that is **not** merged back into develop, which keeps its local
placeholder. This does **not** affect versioning (see
[GitVersion synchronization](#gitversion-synchronization--why-it-still-works)), and the post-release
sync skips when the bump is the only difference (see [Sync Main → Develop](#sync-main--develop)).

---

## How the version is decided

`reusable-version.yml` resolves a CI run's version with a strict priority. The **first** match wins:

```mermaid
flowchart TD
  A[CI run] --> T{"PR title =<br/>chore(release): vX.Y.Z ?"}
  T -- yes --> TV["version = the title (exact)"]:::win
  T -- no --> B{"context is a<br/>release/v* branch ?"}
  B -- "PR into release/v*" --> BV1["X.Y.Z-prNN.NN (preview)"]:::win
  B -- "push to release/v*" --> BV2["X.Y.Z (branch name)"]:::win
  B -- no --> G["GitVersion<br/>(highest repo-wide tag)"]:::win
  G --> F{"GitVersion failed?"}
  F -- yes --> FB["fallback: Directory.Build.props / branch name"]:::warn
  classDef win fill:#1b5e20,color:#fff
  classDef warn fill:#8d6e00,color:#fff
```

- **Release-PR title override** exists so the **preview comment equals what publishes.** The title,
  the branch name and the published version must all be the same stable `X.Y.Z`; `release.yml`
  refuses anything else before tagging.

> [!WARNING]
> **The release PR title IS the version string, and nothing may follow it.** Put any description
> in the PR body. A title like `chore(release): v0.1024.0 (reconcile)` is refused by
> `Plan · Is this a release?`. To recover after a bad title merged, re-dispatch rather than re-title:
> `gh workflow run release.yml --ref main -f version=X.Y.Z -f release_type=auto -f dry_run=false`.
> **`dry_run` defaults to `true`**, so omitting it is a silent no-op that reports success.

- **Release-branch override:** on a release branch the branch name is the version (GitVersion
  would pick the highest repo-wide line, which is wrong on an older-line hotfix branch). A beta or
  rc takes the branch's number plus its label (F3).
- **GitVersion** handles everything else (feature PRs, develop).
- **Fallback** only fires if GitVersion itself errors.

**The resolved version is then used identically for pack, publish and tag:**

```
resolved version ──► dotnet pack -p:Version="$VERSION"   (the .nupkg version)
                 ├──► dotnet nuget push                    (publishes that exact version)
                 └──► git tag -a "v$VERSION"               (records it for GitVersion)
```

---

## Version increment rules

**Every release is at least a MINOR bump. The patch band is reserved for hotfixes.**

| Channel | Band | Who picks the number |
|---|---|---|
| develop (alpha) | **next minor**: `0.(Y+1).0-alpha.N` above the last tag | GitVersion (`develop: increment: Minor`), `N` = commit height |
| release cut | **minor**: `0.(Y+1+N).0` for develop's `0.(Y+1).0-alpha.N` | Start Release, `release_type: auto`: the [rollup](#version-rollup) of GitVersion's base and alpha number |
| beta, rc | the release branch's own number | Release Prerelease, numbered from the existing tags |
| stable | the branch number **plus** each beta and rc label's latest number | the stable publish, from the cut's rollup record and the line's tags |
| hotfix | **patch**: `0.Y.(Z+1)` on an existing line | the `release/vX.Y.Z` **branch name** |

**Why (learned the hard way, 2026-07):** a deliberate cut once used develop's own label in the same
band (`0.959.1-alpha.1`) and sorted **below** an already-published develop build
(`0.959.1-alpha.12`), invisible to latest-version resolution. Two rules now make that impossible:
disjoint **bands** (develop computes one minor above the last tag) and disjoint **labels** (`alpha`
is develop's alone; release branches publish `beta` and `rc`).

**An open series pins its number.** Once `vX.Y.Z-beta.1` is tagged, GitVersion moves past `X.Y.Z`
(verified by running it: with `v0.2451.0-beta.1` as the highest tag, `auto` computes `0.2452.0`).
If that release is abandoned (F6) and re-cut, Start Release with `auto` offers `X.Y.Z` again
rather than skipping it: an open series is the highest `X.Y.Z` with beta or rc tags, no stable tag,
and above the highest stable release. `major`, `minor` and `patch` start a new number instead and
warn that the open series is left behind. `manual` is **recovery only** and accepts only `X.Y.Z`.

### Version rollup

**The rule (owner decision, #2136).** A stable release's version is computed from the prereleases of its
line: for each distinct prerelease label published since the last stable release, take that label's
latest number, sum them, and add the sum to the target component. With the minor as the target the patch
resets to 0; the result carries no suffix.

| Line since the last stable | Release | Run summary |
|---|---|---|
| `0.2627.0-alpha.674` | `0.3301.0` | `alpha 674 = 674 -> 0.3301.0` |
| then `beta.5` | `0.3306.0` | `alpha 674 + beta 5 = 679 -> 0.3306.0` |
| then `rc.3` | `0.3309.0` | `alpha 674 + beta 5 + rc 3 = 682 -> 0.3309.0` |
| `alpha.2`, `beta.5`, `rc.3` | `0.2637.0` | `alpha 2 + beta 5 + rc 3 = 10 -> 0.2637.0` |

**The target component is a setting**, `rollupTarget` in `.github/release-version.json`: `minor` (the
default) or `patch`. Moving to the patch after v1.0 is a one-line change to that file; `1.4.0-alpha.674`
would then ship as `1.4.674`. A cut records the target it used, so changing the file never alters a
release already in flight.

**Where it is computed.** Betas and rcs are published from the release branch after it is cut, so the
final number is known only when the release PR merges. The number is therefore computed twice, by one
function (`.github/scripts/Get-ReleaseVersion.ps1`, tested by `Test · Pipeline scripts`):

1. **The cut** (Start Release, `auto`) adds GitVersion's prerelease number for the cut commit (the
   develop `alpha.N` it is) to GitVersion's base, and names the branch for the result:
   `release/v0.3301.0`. That is the only point where the alpha number is a fact, so the cut writes the
   inputs into the release PR body as a hidden record: `<!-- release-rollup: base=0.2627.0
   target=minor alpha=674 -->`. A release with no betas or rcs ships exactly this number, and the path
   is unchanged: title, branch, preview, packages and tag all agree.
2. **Betas and rcs** publish from the branch at its number, `0.3301.0-beta.N` and `0.3301.0-rc.N`,
   under the same ordering rules as before. Each one raises the stable by one, and Release
   Prerelease's summary says what the merge would now ship.
3. **The stable publish** (`Plan · Is this a release?`) reads the record back, checks that it
   computes the branch's number (a record that does not is refused, with the recovery named), adds
   the latest number of every label tagged on the line (`v0.3301.0-<label>.N`, labels discovered from
   the tags, not listed anywhere), and publishes and tags the sum: `v0.3309.0`. When that differs
   from the branch number, `Build · Repack the tested build at the rolled-up version` repacks the
   release-branch run's tested build at the stable version without rebuilding, exactly as a beta is
   made, instead of promoting the packages the branch packed at its own number. The DLLs inside are
   the tested ones, so their assembly informational version still names the line.

**Why the branch carries the provisional number, not the base.** Naming the branch for the alpha
rollup (rather than for GitVersion's base) keeps every release without betas or rcs on the old path,
keeps the open-series pin, and keeps the bands disjoint: while the release is open, develop computes
one minor above the branch (`0.3302.0-alpha.N`, GitVersion counts the open branch and its tags), and
the stable, at least one above the branch whenever a beta or rc exists, always sorts above every alpha
develop published meanwhile. So `Gate · Alpha is not below NuGet` holds: develop's next band after the
stable is `0.3310.0`, above anything on nuget.org.

**Overrides.** `release_type` `major`, `minor`, `patch` and `manual` keep their meaning and are
overrides: the cut writes no record, so the stable ships the branch's number however many betas or
rcs follow. So do hotfix branches (their release PR is opened without a record) and any release PR cut
before #2136. A continued open series records its own number with no alpha (its alphas were counted
when it was first cut); its betas and rcs still roll up. If GitVersion fails at the cut there is no
alpha fact, so the fallback number is treated as an override.

---

## GitVersion synchronization — why it still works

**GitVersion here derives the base version from the highest tag *repo-wide*, not by branch ancestry.**
This is load-bearing and easy to get wrong, so it's worth proving:

- The highest tag is `v0.2450.0`, and it is **not** reachable by ancestry from `develop` (it lives on
  the main-side merge commit, which is never merged back — see [branching](#branching-model-gitflow)).
- Yet develop computes `0.2451.0-alpha.75` (GitVersion 6.2 with this repo's `GitVersion.yml`; GitVersion 7
  computes the same versions, #2642).

The only way `0.2451.0` can appear is GitVersion taking `v0.2450.0` (the highest tag anywhere in the
repo) and applying develop's `increment: Minor` + `label: alpha` + commit height. A prerelease tag
counts too: with `v0.2451.0-beta.1` as the highest tag, develop computes `0.2452.0-alpha.N`, even
before the release syncs back to develop, and so does `start-release` with `release_type: auto`.
That is why an open beta/rc series pins its number (see [Version increment rules](#version-increment-rules)).
So:

```mermaid
flowchart LR
  CHOOSE["you choose a version<br/>(title / branch / manual)"] --> TAG["git tag vX.Y.Z<br/>on publish"]
  TAG --> HIGH["becomes the highest<br/>repo-wide tag"]
  HIGH --> GV["GitVersion base<br/>advances to X.Y.Z"]
  GV --> NEXT["develop → X.(Y+1).0-alpha.N<br/>next start-release → correct base"]
  NEXT -.-> CHOOSE
```

**Consequences:**
- Every release **must** create a tag (it does — `release.yml` and `nuget-publish.yml` both tag).
  Develop alphas intentionally don't tag; they derive from the base tag + height.
- A **manual/override** version is still reflected, because it is what gets tagged.
- `release.yml` **fails if the tag already exists** — you can never re-publish a version, and the
  tag history can never silently disagree with GitVersion.
- The **Protect release tags** ruleset refuses moving or deleting any `v*` tag, for every actor.
- The **Restrict release tag creation** ruleset refuses creating a `v*` tag to anyone but the release
  app and repository admins, who are the recovery path when a tag step fails (see *Which identity
  writes*). It is a ruleset of its own because a bypass applies to every rule in a ruleset: in the
  first one, the app could also move or delete tags.
- A **lower** version (a backport tag `< highest`) will not advance the mainline base — correct.

### The GitVersion tool (GitVersion 7)

The version steps in `reusable-version.yml`, `start-release.yml` and `release.yml` install GitVersion
7.0.x with `gittools/actions/gitversion/setup` v5 (#2642). Four things move together, and
`.github/scripts/tests/GitVersionTooling.Tests.ps1` fails when one drifts:

- **The action major and `versionSpec`.** Setup action v5 accepts only GitVersion 7.0.x; v4 installed 6.x.
- **The `GitVersion.yml` layout.** GitVersion 7 reads settings nested under `calculation` (and
  `output`), and rejects the flat GitVersion 6 file with `GVCONFIG_LAYOUT`. GitVersion 6 rejects the
  nested one. Convert with `dotnet-gitversion config migrate`; check with
  `dotnet-gitversion config validate --config GitVersion.yml`.
- **The command line.** GitVersion 7 takes POSIX arguments only: `--config`, `--output file`,
  `--output-file`, `--show-variable`, `--no-cache`. CI also passes `--telemetry-opt-out`, because
  GitVersion 7 samples CLI usage by default.
- **The JSON names.** GitVersion 7 renamed `PreReleaseTag` (`alpha.855`) to `PreReleaseLabel`, and
  the old `PreReleaseLabel` (`alpha`) to `PreReleaseLabelName`. A step that reads a removed name gets
  `null` from `jq` and no error, so the version would lose its prerelease suffix without failing.
  The same holds for a step output: a read of `steps.<id>.outputs.<name>` that the step never wrote is
  an empty string, also without an error. `.github/scripts/Find-UnwrittenStepOutputs.ps1` (and its
  tests) fails any such read in a workflow or composite action (#2648).

GitVersion 7 computes the same versions as 6.2 did on every branch shape: develop alphas, main,
`release/v*` branches with and without beta and rc tags, a current-line hotfix branch, `hotfix/*` and
`fix/*` branches into it, feature branches and a pull request merge ref, both locally and with the
GitHub Actions environment. To compare two GitVersion versions, put each one's file at
`GitVersion.yml` in the repository root and pass `--no-cache` (`/nocache` before 7). GitVersion
6.2 ignores `/config` when the file has any other name and silently computes with its built-in
defaults, so a comparison against a renamed file compares against the defaults.

A branch cut before the move keeps its own workflows and its flat `GitVersion.yml`, so it keeps
running GitVersion 6.2 and stays consistent.

---

## The approval gate

The `push` job in `nuget-push.yml` declares `environment: nuget-publish`, which has a **required
reviewer**. Every publish path funnels through it, so **nothing reaches nuget.org without an approval**
in the GitHub Actions UI. (`release-approval`, used by release.yml's "Approve Release" job, has no
reviewers and auto-passes — the real gate is `nuget-publish`.)

### Where a publish may run from

`nuget-publish`, `nuget-publish-auto` and `release-approval` each carry a deployment-branch policy
admitting `develop`, `main` and `release/**`. A run from any other ref, including a manual
`nuget-publish` dispatched from an unreviewed branch, is refused before the job starts, so no branch's
own copy of a workflow can reach the publishing identity. `nuget-publish.yml` also refuses a `ref`
input no protected branch contains.

That is why `release.yml` starts from the **push** a merged release PR makes to `main`, not from the
`pull_request` event: GitHub evaluates the policy against the run's ref, and a `pull_request` run's
ref is `refs/pull/N/merge`. The push run finds the release PR through the merge commit
(`repos/…/commits/<sha>/pulls`) and applies the same title and branch checks as before. Admitting
`refs/pull/*/merge` instead would let any pull request's workflow in.

### Which identity writes

Every write that must start CI, or that only one identity may make, goes through the
**`whizbang-release-bot`** GitHub App: each job mints a short-lived installation token
(`actions/create-github-app-token`, from `RELEASE_APP_ID` and `RELEASE_APP_PRIVATE_KEY`) scoped to the
one repository and the permissions it needs. No personal access token is involved, so nothing
long-lived belongs to a person.

**The app's secrets are environment secrets, not org secrets.** A workflow file pushed on any branch
runs, so an org or repository secret is readable by anyone who can push a branch. The two live only in:

| Environment | Branches | Approval | Used by |
|---|---|---|---|
| `release-app` | `develop`, `main`, `release/v*` | none | every job in the table below except the cut |
| `release-cut` | `develop`, `main` | a `build-admins` member | `start-release.yml` (cutting a release) |

A job reads them only by declaring one of those environments (`Test · Pipeline scripts` fails any job
that reads them without one, `.github/scripts/tests/ReleaseSecrets.Tests.ps1`). Prefer minting the token
in a job of the workflow the event started, as every publish job does. A job inside a reusable workflow
declares the environment itself, **and** every caller passes `secrets: inherit`: GitHub hands a reusable
workflow's job an environment secret only when the caller passes it, even though the value comes from
the called job's environment, and a caller that passes nothing leaves it an empty string with no error
until the step that reads it fails. Declaring the names under `workflow_call.secrets` does not deliver
them (#1477 tried; #1796 fixed it). `nuget-publish.yml` is the one reusable workflow that still mints the
token, and both its callers pass `secrets: inherit` (guarded by the same test file).
`nuget-publish.yml` mints the token in `release-app-ready` before anything is pushed, so a run that
could not tag fails before the packages are public. Branch creation under `release/` is limited to
build admins and the release app, so nobody else can make a branch the environment accepts.

| Write | Where | App permissions |
|---|---|---|
| Release branch push and release PR | `start-release.yml` | contents, pull requests, workflows |
| Release PR for a current-line hotfix | `ci.yml` → Plan · Route the hotfix by line | pull requests |
| Merge-back branch and PR into `develop` | `release.yml` → Merge back · Main to develop, `ci.yml` → Merge back · Hotfix to develop (steps in `.github/actions/sync-develop`) | contents, pull requests, workflows |
| `v*` tag | `release.yml`, `nuget-publish.yml` | contents, workflows |
| README numbers PR | `readme-refresh.yml` | contents, pull requests |
| Docs site test status and security advisories, and its release | `ci.yml` → Report · Test status to docs, `security-advisories-docs.yml` | contents, pull requests, actions (docs repository only) |
| `docs-pr-changed` dispatch to this repository, so a docs pull request re-runs the library review check it satisfies (#1806) | the docs repository's `library-review-recheck.yml`, in its own `release-app` environment | contents (this repository only: a repository dispatch is a contents write) |

**Commits are created through the API, not pushed.** The develop, main and release rulesets require
signed commits, and a `git push` of a workflow's own commit is unsigned. So the release branch (its
main merge and version bump), the merge-back branch and the README branch are published with
`.github/scripts/Publish-SignedCommit.ps1`: it recreates each local commit through the REST commits
API with no author or committer, which GitHub signs as the app, checks each tree matches the one git
built, then creates or moves the branch. The docs-site branches are squash-merged, so only GitHub's
signed squash commit lands and they keep `git push`.

**One job only reads with the app.** The weekly settings drift check (`settings-drift.yml`, #1468)
mints a token with read-only permissions (administration, environments, members and organization
administration), because `GITHUB_TOKEN` cannot read rulesets' bypass actors, the Actions settings, the
teams or the organization's settings. It compares them with `.github/settings-baseline.json` and opens
or updates one issue labeled `security` (with `GITHUB_TOKEN`) for each run that finds a difference. The
app holds those four read permissions for this job alone; the release jobs never request them. One thing
it cannot see: GitHub shows a ruleset's bypass actors only to someone who can edit the ruleset, so the
check lists them as not checked rather than give a release bot write access to the settings. The
baseline still records them, so changing who can bypass is reviewed in the baseline pull request, and the
organization audit log records any change made outside one. After
changing a setting on purpose, refresh the baseline in a pull request:
`pwsh .github/scripts/Test-SettingsDrift.ps1 -Mode Capture -Repository whizbang-lib/whizbang -OutFile .github/settings-baseline.json`.

**Only allowed actions run** (#1467): GitHub's own, verified Marketplace creators and the patterns in
`.github/allowed-actions.txt`, all pinned to a full commit SHA. A new action goes into that file and the
repository's Actions setting together; the drift check reports the setting if the two disagree.

**Release tags are signed** (#1438). The app pushes the tag, but the signature is the workflow's own:
`.github/actions/signed-tag` signs it keylessly with Sigstore (gitsign), using the job's GitHub OIDC token,
so the certificate names `release.yml` or `nuget-publish.yml` and the ref it ran on, the same identity as
the packages' provenance. The action verifies the signature against that identity before it pushes, which
is the check SECURITY.md ("Verifying a Release") gives consumers. Both tagging jobs need `id-token: write`.
The gitsign binary is a pinned, checksum-verified release download, not a third-party action.

A PR or push made with `GITHUB_TOKEN` starts no workflow, which is why these are not `GITHUB_TOKEN`.
The tag is because the tag ruleset lets only the app create a `v*` tag, and GitHub Actions cannot be
a ruleset bypass actor. GitHub releases and everything else stay on `GITHUB_TOKEN`.

### What a stable GitHub release carries

A stable release attaches, after the NuGet push succeeds:

- every package (`*.nupkg`) and its SHA-256 (`*.nupkg.sha256`);
- every package's software bill of materials, `<id>.X.Y.Z.cdx.json` (CycloneDX, #1440), written at pack
  time by `.github/actions/package-sbom` from the locked restore, carried in the packages artifact, and a
  subject of the provenance below. `verify-packages` fails a set missing one (the stable promote only
  warns, for a hotfix of a release packed before SBOMs existed). Betas and rcs attach them too;
- `whizbang-X.Y.Z.sigstore.json`: the Sigstore bundle `nuget-push` produced when it attested the
  packages, a keyless signature over a SLSA v1 provenance statement naming every package by digest;
- `whizbang-X.Y.Z.intoto.jsonl`: that bundle's DSSE envelope, the in-toto provenance on its own.

Both are the attestation already recorded in the repository's attestations, attached so a consumer or a
scanner (OpenSSF Scorecard's Signed-Releases check) finds them on the release. Verify a package with
`gh attestation verify <package>.nupkg --repo whizbang-lib/whizbang`. Because the assets come from the
push, the attach job waits for the `nuget-publish` approval like the push does.

### Standing the gate down

Set the repository variable **`PUBLISH_WITHOUT_APPROVAL`** to `true` and every publish goes straight
out, for as long as it stays set. Unset it to put the gate back. Nothing else changes: same job, same
packages, same attestation.

It works by choosing the environment rather than by skipping the wait, because the wait belongs to
the environment and a job cannot ask to be reviewed conditionally:

| `PUBLISH_WITHOUT_APPROVAL` | environment | behavior |
|---|---|---|
| unset, or anything but `true` | `nuget-publish` | waits for a required reviewer |
| `true` | `nuget-publish-auto` | publishes unattended |

Two things to do before the first time you set it:

1. **Create the `nuget-publish-auto` environment** with no protection rules. A publish that names an
   environment which does not exist does not fall back to the protected one.
2. **Give nuget.org a trusted-publishing policy that accepts it.** The OIDC token carries the
   environment name, so a policy naming `nuget-publish` rejects a token minted under
   `nuget-publish-auto` with a policy mismatch. Either add a second policy or drop the environment
   from the existing one. This fails at the push, after the packages are built, attested and
   uploaded — not at the gate.

A run that published without review says so in its job summary, so the two cases do not read alike
afterwards.

```mermaid
sequenceDiagram
  participant CI as CI (release-branch run)
  participant Env as nuget-publish env
  participant You as Required reviewer
  participant Nuget as nuget.org
  CI->>CI: pack + full matrix (the bits that ship)
  CI->>Env: request deployment
  Env-->>You: "approval needed" (+ Pushover)
  You->>Env: Approve
  Env->>Nuget: dotnet nuget push (OIDC)
```

---

## CI skips redundant matrices (queue-validated + ff-validated + release-pr)

Every merge used to run the full test matrix **three** times — the PR run, the merge-queue run,
and the post-merge develop push run, and every release cut ran it twice over one commit. Three
guards in `ci.yml` remove the redundant legs while keeping every publish gate provable. A
fast-forward merge now runs the matrix **once** (the PR run); a real merge (develop moved) runs it
**twice** (PR + queue); a release, from cut to main, runs it **once** (the release-branch push run).

### ff-validated — skip the redundant *queue* matrix on a fast-forward

When a single PR's branch already contains the current develop tip, the merge queue's
prospective-merge commit has a tree **byte-identical** to what the PR run already tested in full.
`ff-validated` (merge_group runs only) detects this and skips the build, format, the six suites and
quality in the queue run:

- It reads the queue commit's parents: exactly two (base + one PR head) means a single-PR group;
  more means a batch, which the PR runs never tested as-merged → full matrix.
- It requires the queue commit's **tree** to equal the PR head's tree (the merge added nothing: a
  true fast-forward), **or to differ only in inert paths** (`.github/inert-paths.txt`: docs, plans,
  root Markdown). develop is append-only, so an identical tree proves the PR run's own test-merge
  was this exact tree; an inert-only difference changes nothing that builds or tests. A difference
  in any other file, however unrelated it looks, is a combination no run tested and runs the full
  matrix. (Measured: docs-only moves are rare here; this mostly matters for fast-forwards.)
- It requires the PR run for that head to have gone fully green **including Quality**, so a
  dependabot PR (whose Quality is skipped) still gets a real queue run.
- It requires that PR run's **build manifest** to still be live, because a skip also skips the
  queue's own **Build**: the develop push's verify-rebuild then reads the PR run's manifest instead
  (below), re-proving that the pushed tree is the PR head's.
- Any uncertainty (batched group, moved develop, missing or non-green PR run, expired manifest)
  falls through to the full queue matrix, build included.

Escape hatch: repo variable `QUEUE_RUN_FULL_MATRIX=true` forces the full queue matrix.

Since #2070 a pull request into `develop` runs neither Quality nor the integration suites, so its run
never satisfies "fully green including Quality" and the queue always runs the full matrix: the queue
is where each change is tested, once. The fast-forward skip still applies when a pull request ran the
full matrix itself (`PR_RUN_FULL_MATRIX=true`).

### queue-validated: skip the redundant *develop push* matrix

A develop push carries a tree another run already tested: the merge queue fast-forwards develop to
the **exact SHA** it just ran, so the post-merge push used to re-test identical bytes for ~35-40
minutes before the alpha could publish.

A **release cut** used to reuse the tested develop commit's results too. It no longer does (#2135):
develop builds and tests `net11.0` only, a release branch builds, tests and packs `net10.0` and
`net11.0`, so the develop run never tested or built what the release ships. Every release-branch push
runs the full matrix on both frameworks.

`ci.yml` short-circuits the develop push while keeping the publish gate provable:

- **queue-validated** decides, on develop pushes only, targeting the pushed SHA.
- **find-tested-run** (`.github/actions/find-tested-run`, the one copy of this lookup) finds the
  evidence for the target: the successful `merge_group` run, and the run holding its coverage and its
  determinism manifest (the queue run, or on a fast-forward the PR run, after proving the trees are
  identical). `validated` is true only if **both** are still live; otherwise the full matrix runs.
  Found ⇒ the six suites and quality skip in the push run.
- **verify-rebuild** replaces them on the publish path. It compares two determinism manifests
  (`reusable-build.yml` uploads one on every run): the one of the run that built this tree (the
  queue run, or on a fast-forward the PR run) and the one this run's own `Build · Compile` wrote,
  which describes the very bits pack ships. It requires the **same SDK** and the **same assembly
  set**. Same commit SHA + same SDK + same assembly set is the safety argument: identical source on
  an identical toolchain behaves like what the suites tested. It builds nothing: until #2068 it
  rebuilt the whole solution at the queue's placeholder version (15 to 26 minutes per develop push)
  to enforce exactly these two facts. It does not compare hashes: the two builds stamp different
  versions into every assembly, so every hash differs by construction. Byte-for-byte identity is
  proven where the version is the same, by the [reproducible-build check](#reproducible-builds) on
  every release branch and weekly on develop. Tamper-evidence for the published bits is the SLSA
  provenance attestation. A docs-only merge builds nothing, so there is nothing to compare and the
  job passes.
- **Compile uploads no per-suite build slices** on this path: no suite runs, so nothing would read them.
- **reupload-reports** republishes the tested run's coverage and TRX into the push run, both to
  Codecov and as its own `coverage-republished` artifact, so the Codecov baseline, Test Analytics,
  and the docs test status keep working unchanged. Quality recognizes a run that republished
  instead of running suites.

`prerelease-publish` accepts either gate: every suite green **in this run** (the old invariant,
still the path whenever queue validation is absent — a standalone push, an expired queue run,
the escape hatch), or **queue-validated + verify-rebuild green**.

**Escape hatch:** on develop, set the repo variable `PUSH_RUN_FULL_MATRIX=true` and re-run **all jobs** on
the push run to force the full matrix. That is the remedy when verify-rebuild refuses a
toolchain drift (e.g. an SDK patch released in the minutes between the queue run and the push
run) — the publish stays blocked until either the drifted rebuild is validated by real suites or
the next merge lands.

### release-pr — skip the redundant *release PR* and *main push* matrices

Two events re-test a tree another run already covers, and `release-pr` makes both yield **format,
build and the six suites** (and so pack) to that run:

- **The release PR.** `start-release` pushes `release/vX.Y.Z` **and** opens the release PR at the same
  commit. The push run must run everything, because only it can publish; the PR run only gates the
  merge. The PR's `Gate · CI result` waits for the push run's gate and passes only if it ends green;
  the push run may itself have reused develop's tested results, so its suite checks can be absent,
  and nothing on `main` requires them by name. It yields only to a push run that can still report
  green: one already **canceled or failed** keeps the matrix in the PR run.
- **The main push.** Merging the release PR pushes `main`, whose tree is byte-identical to the
  release-branch tree that just went green (`start-release` merges main in first). The push to main
  yields to that release-branch run: about 46 minutes per release. It fails safe: a non-merge push,
  a merge that changed the tree, or no green release-branch run keeps the full matrix. The check reads
  the merge's second parent and both trees from the commits API: until #2068 it ran `git fetch` in a
  job with no checkout, which always failed, so every main push silently ran the full matrix.

**Quality never yields.** SonarScanner runs only on a pull request or on `main`, so the release PR's
Quality and the main push's Quality are the only analyses those trees get (the release-branch push
run's Quality checks coverage but does not scan, and has no `Analyze · Quality build`). Each one takes
its **coverage from the run it yielded to** (`coverage-run-id`), waiting for that run's suites,
because its own run produces none. That is the only Quality that still waits: everywhere else
`Analyze · Quality` needs every suite and starts once they have finished, while the Sonar-wrapped
build runs beside them as `Analyze · Quality build` (#2068).

Each release-PR yield posts one **sticky PR comment** naming the push run. If that run is later
canceled or fails, the PR's gate fails and names it: **re-run the push run**
(`gh run rerun <id> --failed`), then re-run the PR's failed jobs so its gate reads the new result.

**Escape hatches:** repo variable `RELEASE_PR_FULL_MATRIX=true` (then re-run the PR's CI run) forces
the full matrix in a release PR run; `MAIN_PUSH_FULL_MATRIX=true` does the same for a main push.
Unset them afterwards.

---

## `Directory.Build.props`

- On `develop` it holds a **local placeholder** like `<Version>0.100.0-local.111</Version>`.
- The **pipeline stamps** the real version at build time (`-p:Version=…`); it does **not** read the
  version from this file — the flow is "gitflow decides the version → pipeline stamps it", *not* the
  other way around.
- `start-release` writes the chosen version into it on the release branch so local builds of that
  branch match; that commit stays on the release branch / `main` and is **not** synced into develop.
- Only edit it for **local** development, and only with a `-local.*`-suffixed value.

---

## Sync Main → Develop

After a release publishes, the `sync-develop` job reconciles main into develop **via a PR, never a
direct push** (develop is protected). The steps live in the `.github/actions/sync-develop` composite
action and have two callers: `release.yml` after a merge to main (source: `main`), and `ci.yml` after an
older-line hotfix publishes (source: the hotfix commit, which never reaches main; see
[Hotfixes](#hotfixes)). Each caller is an ordinary job that declares `environment: release-app`, mints
the release app token and checks out with it, then runs the action (#1796).

- It compares main and develop with a **three-dot diff** (`origin/develop...origin/main`) so it only
  considers what the *release* added, not develop's own post-cut progress.
- If the only difference is the `Directory.Build.props` version bump, it **skips**:
  develop keeps its local placeholder, and versioning doesn't need the bump (GitVersion uses the tag).
- If main has *real* changes develop lacks, it opens a **review PR** into develop with
  `Directory.Build.props` restored to develop's value. Since #2168 that is every release cut by Start
  Release: the gathered changelog (the new version section, the emptied `[Unreleased]` and the deleted
  fragments) comes back this way, together with any stabilization fixes. It normally merges cleanly, because no
  pull request into develop adds under `[Unreleased]` and fragments merged after the cut are files the
  release never touched.

---

## Cutting a release: step by step

**1. Cut (F2).** Actions → **Start Release** → *Run workflow* from `develop`:

| `release_type` | Version | When |
|---|---|---|
| `auto` | GitVersion's base plus its alpha number ([rollup](#version-rollup)), or an open series' number; betas and rcs add to it at the stable | **every normal release** |
| `major` | GitVersion base, major bump; an override, no rollup | a breaking release |
| `minor` / `patch` | GitVersion base, bumped once more; an override, no rollup | rarely: `auto` already lands in the next minor band |
| `manual` + `manual_version` (`X.Y.Z` only) | exactly what you type | **recovery only** |

It refuses while another release PR is open, or if the branch already exists. It creates
`release/vX.Y.Z`, **merges `main` into it** (so the PR is conflict-free, see below), writes the
version into `Directory.Build.props`, **gathers the changelog** into `CHANGELOG.md`'s `## [X.Y.Z]`
section in the same commit ([The changelog](#the-changelog)), and opens the PR `chore(release): vX.Y.Z`
into `main`, where the assembled notes are reviewed. The
push runs the full matrix once (CI · 4 release candidate); the PR's own run reuses those results and
runs only its Sonar analysis on their coverage.

**2. Prerelease, as often as needed (F3).** Actions → **Release Prerelease**, "Use workflow from" =
`release/vX.Y.Z`, choose `beta` or `rc`. It publishes the branch head's tested build as the next
`X.Y.Z-beta.N` or `X.Y.Z-rc.N` and tags it on the branch:

| Tags so far for `0.2452.0` | Choose | Publishes |
|---|---|---|
| none | `beta` | `0.2452.0-beta.1` |
| `-beta.1` | `beta` | `0.2452.0-beta.2` |
| `-beta.1`, `-beta.2` | `rc` | `0.2452.0-rc.1` |
| `-rc.1` | `beta` | **refused**: a beta would sort below the rc already shipped |
| `0.2452.0` | either | **refused**: it shipped; that's a hotfix |

It refuses unless the branch head's CI run is complete and green and its build is still kept (7 days
on a release branch). The packages are that build **repacked**, not rebuilt: every DLL is
byte-identical to what the suites ran; only the package version differs. (The assemblies'
informational version therefore reads `X.Y.Z`; the package version is authoritative.)

**3. Stabilize (F4).** Fixes go in as PRs from `fix/*` into `release/vX.Y.Z`. Each push re-tests the
branch; publish the next beta or rc when ready.

**4. Ship (F5).** Merge the release PR **with a merge commit**, then approve `nuget-publish` in the
Actions UI. `release.yml` computes the stable version (the branch number plus the latest beta and rc
numbers, [Version rollup](#version-rollup)), promotes the tested packages (below) or, when that differs
from the branch number, repacks the same tested build at it, tags `main`, and syncs `main` back to
`develop`. The push to `main` (CI · 5 released) reuses the release branch's results and records the
main-line Sonar analysis.

> **Why start-release merges main first.** `main` carries the *previous* release's version in
> `Directory.Build.props` while `develop` keeps its local placeholder, so the two have diverged
> (`main` is not an ancestor of `develop`). Without reconciling, **every** release PR would conflict on
> that one line. `start-release` merges `main` into the fresh release branch and resolves that single
> expected conflict (the version is re-stamped immediately after), so the PR to `main` opens clean
> without ever touching develop's placeholder. Any *other* conflict fails the run loudly. It is also
> what makes the merged tree byte-identical to the tested one.

### The changelog

Every pull request used to add its entry at the top of `CHANGELOG.md`'s `[Unreleased]` section, so any
two open pull requests conflicted, and nothing ever turned `[Unreleased]` into a version. Since #2168:

- **A pull request into `develop` adds a fragment**, `changelog.d/<issue>.md` (or `<pr>.md` with no
  issue): front matter naming the category (`Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`,
  `Security`) and optional subsection (`Storage`, `Startup`, ...), then the entry. The format and the
  allowed headings are in `changelog.d/README.md`. Every pull request writes its own file, so fragments
  never conflict.
- **The cut gathers them.** Start Release's `Gather the changelog fragments` step runs
  `.github/scripts/Merge-ChangelogFragments.ps1 -Version X.Y.Z` after writing the version, and the
  result is part of the one `chore(release): bump version to X.Y.Z` commit, published signed through
  `Publish-SignedCommit.ps1` like the bump. It renders every fragment, together with anything still
  under `[Unreleased]`, into `## [X.Y.Z] - <cut date, UTC>` below an empty `## [Unreleased]` heading,
  ordered by category, then subsection, then fragment number (entries already under `[Unreleased]` first
  in their group), and deletes exactly the fragments it read. Fragments merged into develop after the
  cut are not on the release branch, so they wait for the next release. The run summary shows the
  section; the release PR shows it for review.
- **Preview it any time:** `pwsh .github/scripts/Merge-ChangelogFragments.ps1 -Version X.Y.Z -DryRun`
  prints the section a cut would write and changes nothing.
- **A malformed fragment fails the cut**, naming the file, before anything is written or pushed: fix it
  by a PR into develop and cut again. `Test · Pipeline scripts` reads every fragment in the tree on each
  pull request and in the merge queue, so one rarely gets that far.
- **Release branches edit `CHANGELOG.md` directly.** A stabilization fix or hotfix PR into
  `release/vX.Y.Z` writes its entry in that version's section (a hotfix branch cut from a tag adds the
  `## [X.Y.Z] - <date>` heading itself), never under `[Unreleased]`: the sync back to develop would
  carry those lines into the next release too. A fragment there is refused, since no gather is left to
  pick it up. Corrections to the assembled notes, including the date, go in the same way.
- **A rolled-up stable ships under a higher number than the heading** when betas or rcs were published
  ([Version rollup](#version-rollup)). Rename the heading by a PR into the release branch after the last
  prerelease, to the number Release Prerelease's summary printed.
- **The rules are enforced.** `Gate · Pull request type` refuses a pull request into develop that adds
  lines under `[Unreleased]` (the `sync/*` back-merge is exempt) or a fragment on a pull request into a
  release branch, and takes a breaking change's **Upgrade:** note from the fragment (from
  `CHANGELOG.md` on a release branch). The review checks' `pr.changelog` finding asks a library feat or
  fix for a fragment, or for a `CHANGELOG.md` entry on a release branch.

### Releases promote the tested packages

`release.yml` never rebuilds. The release-branch push run already packed every package at the release
version, and either ran the full matrix against exactly those bytes or (a clean cut) proved its build
equivalent to the tested develop build, so the release publishes that run's `nuget-packages-<run>`
artifact as-is. `Plan · Locate the tested packages` runs **before anything is
tagged** and fails closed if any of these does not hold:

- HEAD's tree is byte-identical to the tested release-branch tree;
- that release-branch run is green;
- its package artifact still exists (kept 7 days on a `release/v*` run).

The run search can briefly miss a run that finished minutes earlier (#926), so the lookup
(`.github/scripts/Find-TestedPackages.ps1`) asks by commit and then by listing the release branch's
push runs, and retries for about two minutes before it fails. It waits on a run that is still going;
a run that ended red, or an artifact listed as expired, fails at once. The error says which of the
three failures it is (no run found, run not green, packages missing) and names that one's recovery.

`Plan · Is this a release?` has already required that the PR came from `release/vX.Y.Z` with the same
stable number in its title, and every package must carry exactly the version being published (the one package list,
`.github/nuget-packages.txt`, checked by `.github/actions/verify-packages`). A failure leaves no tag
and no draft release behind. It never falls back to a rebuild: that would publish bytes no suite ran
against. A rolled-up stable (betas or rcs were published, so the version is above the branch number) is
the one case that does not promote the packages as they are: `Build · Repack the tested build at the
rolled-up version` packs the same run's tested build at the stable version with `reusable-pack.yml`, as
Release Prerelease does, so the DLLs are still the tested bytes.

### Prerelease vs final

- A version **with** a label (`-beta.1`, `-rc.1`) publishes as a **GitHub Pre-Release** and a NuGet
  prerelease. Use it to give consumers a **complete, consumable** build to validate.
- A version **without** a label is a **stable** release. The stable tag (`v0.2452.0`) is distinct
  from every prerelease tag, so shipping never collides.

---

## Hotfixes

A **bugfix** branches from `develop`, merges through an ordinary PR, and ships in the next release:
nothing special (F1). A **hotfix** ships out of band on a `release/vX.Y.Z` branch cut by hand from the
tag of the line it patches:

1. `git switch -c release/v0.2450.1 v0.2450.0` and push the branch **before** the fix. The creation
   push is ignored.
2. Current line: commit the fix and push; the release PR it opens runs the gate. Older line: put the
   fix on `fix/<name>` and open a PR into the hotfix branch; merging it publishes.

The push run's `Plan · Route the hotfix by line` compares the branch version with the highest stable
tag:

| Line | Example (highest stable `0.2451.0`) | What happens |
|---|---|---|
| **Current** (above it), F7 | `release/v0.2451.1` | It **opens the release PR into `main`** (title `chore(release): v0.2451.1`) instead of publishing. From there it is an ordinary release: beta/rc if wanted (F3), then merge (F5), which syncs develop. |
| **Older** (at or below it), F8 | `release/v0.2450.1` | The fix must arrive as a PR **into** the hotfix branch (a direct push is refused), so its coverage and Sonar gate runs on it. Merging that PR publishes through `Publish · Hotfix (older line)` (after the approval gate), then `Merge back · Hotfix to develop` opens a **develop-only** back-merge PR. It never touches `main`, which would regress main to an older release. |

Either way the fix reaches develop, so the next cut cannot silently ship without it. The fix PR writes
its changelog entry in `CHANGELOG.md` under a `## [X.Y.Z] - <date>` heading for the hotfix, not as a
fragment ([The changelog](#the-changelog)). The back-merge
PR may conflict when the lines have diverged; resolve it like any PR.

---

## Recovery

| Symptom | Cause | Do this |
|---|---|---|
| Release PR's `Gate · CI result` failed: "the suites ran in run N, whose gate ended ..." | the release-branch push run it yielded to was canceled or failed | Re-run that run: `gh run rerun <id> --failed` (the sticky PR comment names it), then re-run the PR's failed jobs. Or set `RELEASE_PR_FULL_MATRIX=true` and re-run the PR's CI, then unset it |
| `Gate · CI result` failed: "X is skipped, but nothing proves this tree was tested anywhere else" | a suite was skipped by a condition that is not one of the gate's proven paths | A workflow bug: find why the job's `if` skipped it. Never re-run to get past it |
| `Analyze · Quality` canceled at its time limit | on a release PR, the release-branch run it reads coverage from was queued for hours (any other run starts Quality only after its suites finish) | Re-run the failed jobs; the suites' coverage and the analysis state are still there |
| `Analyze · Quality` failed at `Download the analysis state` or `Restore the analysis state` | `Analyze · Quality build` did not finish, or the two halves ran at different checkout paths (a runner-class change) | Re-run the failed jobs; for a path mismatch, keep both halves on the `analyze` class (`.github/WORKFLOWS.md`) |
| `Plan · Locate the tested packages` failed: "No CI push run for ... was found" | the run search kept missing the run (#926), or no push run exists for that commit | `gh run list --workflow ci.yml --branch release/vX.Y.Z --event push`. A green run for the commit listed: the search missed it, so re-run this release's failed jobs (`gh run rerun <release run> --failed`); never re-run the release-branch CI for this. None listed: nothing tested those bytes, so do not publish; find out why the push run never ran |
| `Plan · Locate the tested packages` failed: "ended '...', not success" or "still ..." | the release-branch run went red, was canceled, or had not finished | Fix or re-run it (`gh run rerun <id> --failed`), wait for green, then re-run this release's failed jobs (or `gh workflow run release.yml --ref main -f version=X.Y.Z -f release_type=auto -f dry_run=false`) |
| `Plan · Locate the tested packages` failed: "have expired" or "has no nuget-packages-... artifact" | the release PR sat open past 7 days, or the packages were never uploaded | Re-run **all** jobs of the release-branch run (`gh run rerun <id>`), which rebuilds and re-tests them under the same artifact name, wait for green, then re-run this release's failed jobs (or dispatch as above). This works after the release PR has merged too: `Plan · Route the hotfix by line` sees the branch is already in main and stands aside instead of trying to open a second release PR (#1209) |
| `Plan · Is this a release?` refused the merged PR | the title or branch didn't match `chore(release): vX.Y.Z` from `release/vX.Y.Z` | Re-dispatch as above with the right version; never re-title and re-merge |
| `Plan · Is this a release?` failed: "The release PR's rollup record ... computes A, not the branch's B" | the hidden `release-rollup` record in the release PR body was edited, or does not belong to this branch | Work out the stable by hand from the [rule](#version-rollup) (`pwsh .github/scripts/Get-ReleaseVersion.ps1 -Mode Stable -Line B -Tags "<the line's tags>"` with `RELEASE_PR_BODY` set to a corrected record) and re-dispatch with that version: `gh workflow run release.yml --ref main -f version=X.Y.Z -f release_type=auto -f dry_run=false`. A dispatch with a version other than the branch's repacks the tested build at it |
| `Build · Repack the tested build at the rolled-up version` failed at `Download the tested build` | the release-branch run's `build-<run>` artifact expired (kept 7 days) | Re-run **all** jobs of the release-branch run (`gh run rerun <id>`), wait for green, then re-run this release's failed jobs |
| Release Prerelease refused: "build has expired" / "not green" | the branch head's run is older than 7 days, running, or red | Re-run that CI run (or push), wait for green, retry |
| Release Prerelease refused: "gate did not pass" / "PR's head is not this commit" | the release PR's Quality or SonarCloud check failed, or is still running, on the branch head | Fix it in the release branch through a PR until the release PR is green on its head, then retry |
| Older-line hotfix refused: "pushed directly" | the fix was pushed to the hotfix branch instead of merged through a PR | Put the fix on `fix/<name>`, PR it into the hotfix branch, merge when green |
| Start Release failed at `Gather the changelog fragments`: "changelog.d/N.md: ..." | a fragment (or a heading left under `[Unreleased]`) the gather cannot render; nothing was pushed | Fix the named file by a PR into develop (`changelog.d/README.md` lists the format), check with `pwsh .github/scripts/Merge-ChangelogFragments.ps1 -Version X.Y.Z -DryRun`, then cut again |
| Start Release refused: "release PR still open" | one release is in flight | Merge it (F5) or close it (F6), then retry |
| Develop alpha blocked at `Build · Verify rebuild matches the tested build` | SDK drift between the queue run and the push run's Compile, a different assembly set, or no live manifest | Set `PUSH_RUN_FULL_MATRIX=true` and re-run all jobs on the push run; unset afterwards |
| `Gate · Alpha is not below NuGet` is red on a develop push, or a published prerelease out-sorts develop's current builds ("latest" resolves to old code) | a release cut was abandoned after develop had published in the cut's next band (#872): the open branch raised develop's number, deleting it lowered it again | Find the commit that first published the stale version (its develop run's push log), **tag it with that version** (`git tag -a vX.Y.Z-alpha.N <sha>`; it records a version that really shipped, and develop then computes above it), and **unlist** that version on nuget.org for every package. Never set a version floor in `GitVersion.yml`: versions come from tags only |
| `Merge back · Main to develop` (or `Merge back · Hotfix to develop`) fails at `Mint the release app token`: "The 'client-id' ... input must be set to a non-empty string" | the job cannot read the `release-app` environment's secrets. Until #1796 the merge-back ran inside a reusable workflow whose callers passed no secrets, and GitHub delivers an environment secret to a reusable workflow's job only when the caller passes it, so it read an empty string on every stable release from 2026-10-19 (the `workflow_call.secrets` declaration of #1477 did not change that). Since #1796 the job mints the token itself, so this now means the environment secrets are missing or the job lost its `environment: release-app` | The packages are already published. Check whether anything needed syncing: `git diff --name-only origin/develop...origin/main -- . ':(exclude)Directory.Build.props'` (for an older-line hotfix, `origin/develop...<the hotfix commit>`). Empty means nothing was lost. Otherwise fix the cause by PR. Re-running the failed job re-runs the workflow file of the original commit, so a run from before the fix fails again, as does an older-line hotfix branch cut before it (it runs its own copy of `ci.yml`): open the sync PR by hand instead, from a branch of the source with develop's `Directory.Build.props` restored, published through `Publish-SignedCommit.ps1` (see [Sync Main → Develop](#sync-main--develop)) |
| `Mint the release app token` failed, or a push, PR or tag step after it is refused | the app's private key was rotated or revoked, the `release-app` (or `release-cut`) environment's `RELEASE_APP_ID`/`RELEASE_APP_PRIVATE_KEY` are missing, the run is on a branch the environment does not allow, a cut is waiting for a build admin's approval, the app was uninstalled from the repository, or it lacks a permission that step needs | Fix the app (Settings → Developer settings → GitHub Apps → `whizbang-release-bot`) or the environment secret (repository Settings → Environments), then re-run the failed jobs. Every tag step checks for the tag first, so a re-run after the packages reached NuGet only adds the missing tag. If the app cannot be fixed quickly, a repository admin may push the tag by hand: `git tag -a vX.Y.Z <sha> -m "Release vX.Y.Z" && git push origin vX.Y.Z`. That tag is not signed by the workflow, so it fails SECURITY.md's verification: say so in the release notes |
| `Create and push the signed tag` failed at `gitsign verify-tag` or before it, with nothing pushed | Sigstore (Fulcio or Rekor) was unavailable, or the job lacks `id-token: write` | Check [status.sigstore.dev](https://status.sigstore.dev); re-run the failed jobs once it is up. The tag is created only after the signature verifies, and the tag step checks for it first, so a re-run after the packages reached NuGet only adds the tag. A missing permission is a workflow bug: fix it by PR |
| `Verify the package set` failed: "has no SBOM" | the packages artifact was packed by workflows from before #1440 (a release branch cut earlier, or a build re-used across the change), or `Generate the software bill of materials` did not run | Re-run **all** jobs of the run that packed them, so the pack writes the SBOMs; a release branch cut before the change needs `develop`'s `.github` merged into it by PR first. `Generate the software bill of materials` failing on "No project found" means a package in `.github/nuget-packages.txt` has no `src/<name>` or `tools/<name>` project |
| `Push to NuGet (per package, with retry)` failed: "N of M package(s) not on nuget.org" | nuget.org was slow or refused some packages. Each package is pushed on its own, smallest first, with a 20-minute `--timeout` and up to three attempts inside a 55-minute budget, so one slow package (the CLI is the largest) holds back no other; the step summary lists every package as pushed, skipped or failed (#2839) | Re-run the failed jobs (`gh run rerun <id> --failed`), approving `nuget-publish` again. Before each attempt the push asks nuget.org's flat container whether that version is already there, so a re-run uploads only what is missing. If the same package keeps failing, read its `dotnet nuget push` output in the step log before re-running again |
| A job in a release run failed for a flaky test | a real flake | Re-run the failed jobs to unblock, **and** fix the flake in a PR (flakes are fixed on sight, never parked) |

`dry_run` on `release.yml` defaults to `true`: a dispatch without `-f dry_run=false` reports success
and publishes nothing. Its **Plan · Version (dry run)** job prints the version, informational version,
branch and commit from GitVersion's own output for the dispatched ref; before #2648 its GitVersion step
wrote only the SemVer, so an `auto` dry run printed `..` and blank details.

---

## Public API baseline

Every library package is compared with the **last stable release** when it is packed (#1439): .NET package
validation (`EnablePackageValidation`, set in `Directory.Build.targets`) downloads that version from nuget.org
and fails the pack on any change that breaks binary or source compatibility, such as a removed or changed public
member or a dropped target framework. Analyzer and generator packages ship no library to compare, and the
command-line tools are not an API, so they are not checked. The check runs wherever packing does (the merge
queue for a change into `develop`, the pull request for a change into `main` or a release branch), so a break
fails the `Pack` job once breaks block (see below).

**An intended break is recorded, not avoided.** Pre-1.0 every release is a new minor, so breaking changes are
allowed, but each one is written down where a reviewer sees it. Regenerate the suppression files and commit them
with the change:

```bash
pwsh .github/scripts/Compare-PublicApi.ps1 -UpdateSuppressions
```

That builds and packs the tree with `ApiCompatGenerateSuppressionFile=true`, so the SDK rewrites every
`src/<Project>/CompatibilitySuppressions.xml` with each break against the baseline (`CP0002` member removed,
`CP0006` member added to an interface, and so on), the ones already recorded included. It stamps the baseline's
own version with a `-local` label (`-Version` overrides it), because the placeholder in `Directory.Build.props`
is lower than any release and would be reported as an assembly identity change (`CP0003`) in every package. It
deletes the incremental validation markers first (see the end of this section), and it puts back the comments at
the top of each file, which the SDK replaces with its own. A file it creates says only that: add a comment that
says why the breaks are intended and where the upgrade note is. The diff of those files is the API review; a
suppression for a break nobody meant to make is the signal to fix the code instead.

Run it again whenever several changes that each made a break are assembled into one pull request, so the
files record all of them; each change's own file only knew about its own breaks.

CI's own pull request and merge queue runs, where GitVersion does not run, stamp the baseline's version with a
label (`<baseline>-queue.<run>`, `<baseline>-pr<number>.<run>`, the `Placeholder version` step of
`Plan · Detect changes` in `ci.yml`), so their assembly version equals the baseline's and only real API changes
are reported.

On CI the comparison is its own step, **Compare the public API with the baseline**
(`.github/scripts/Compare-PublicApi.ps1`), after a pack with validation off: a pack error fails the pack step on
its own, and every break is an annotation and a row of the step summary. Before #2605 the pack ended in
`|| true`, the build artifact left out the reference assemblies the check reads, and the placeholder was
`0.0.0`, so nothing was ever compared, and breaks reached `develop` unrecorded. Those breaks were accepted and
recorded, and the step now blocks (`API_BREAKS_BLOCK: 'true'` in `reusable-pack.yml` and `nuget-publish.yml`):
a break that is not in a suppression file fails the run. To run the same comparison locally on a tree built at
the baseline's version:

```bash
dotnet build -c Release -p:Version=<baseline>-local
API_BREAKS_BLOCK=true pwsh .github/scripts/Compare-PublicApi.ps1 -Version <baseline>-local
```

**A new package has no baseline yet.** Its project file sets `<WhizbangUnreleasedPackage>true</WhizbangUnreleasedPackage>`,
which keeps package validation on but skips the comparison with nuget.org, where there is nothing to download
(restore would otherwise fail with `NU1101`). Delete the property after the package's first stable release, when
the baseline is moved.

**After each stable release, move the baseline.** Set `PackageValidationBaselineVersion` in
`Directory.Build.targets` to the version just released, and delete every `CompatibilitySuppressions.xml`: the
breaks they recorded are now in the baseline. CI's placeholder version reads the same property, so it moves too. Do it in one pull request into `develop` right after the
release. Until then, packs still compare with the previous stable and the old suppressions keep applying,
so nothing fails; the PR only stops them from piling up. From 1.0 a break needs a new major as well as a
suppression.

When you check the move locally, start from a clean `obj`: package validation is incremental, and its
`Microsoft.NET.ApiCompat.ValidatePackage.semaphore` under `obj/Release/<tfm>/` does not track the baseline
version, so re-packing an already-packed tree after changing only the baseline skips validation and reports
success. CI always starts clean.

## Gotchas & invariants (for future edits)

- **Never** make the printed/preview version differ from what publishes, except by the
  [rollup](#version-rollup), which the run summaries print. If you change one version source, check all
  three consumers (pack stamp, nuget push, git tag) still agree.
- **Never** push directly to `develop` or `main` — both are protected; use a PR. Automated jobs that
  need to reach a protected branch must open a PR (see `sync-develop`).
- **Concurrency:** the CI concurrency group includes `github.event_name` so a release **PR** run can
  never cancel the release-branch **push** run (a publish must never be canceled mid-push). Don't
  collapse them back into one group — that reintroduces the spurious canceled `Gate · CI result` that
  blocks release merges.
- **Required status checks** are `Gate · CI result` (both branches) and `SonarCloud Code Analysis`
  (main). Renaming either wedges every merge on a phantom "expected" check. A new suite job must be
  added to the gate's `needs` and to `$Suites` in `.github/scripts/Test-CiResult.ps1`, or the gate
  cannot see it.
- **Tags are forever.** Because GitVersion keys on the highest repo-wide tag, a stray high tag
  (e.g. an accidental `v9.9.9`) will hijack every subsequent version. Delete mistaken tags promptly.
- **The develop-push matrix skip is SHA-keyed and fails closed.** `queue-validated` skips the
  suites only when a successful `merge_group` CI run exists for the *exact* pushed SHA, and the
  publish then additionally requires `verify-rebuild`'s same-SDK + same-assembly-set check.
  Anything else — a direct push, an expired queue run, SDK drift, a changed assembly set,
  `PUSH_RUN_FULL_MATRIX=true` — falls back to the full matrix or blocks the publish. Never widen
  the match beyond the exact SHA. Do not add a hash comparison to verify-rebuild: its two builds
  stamp different versions, so their hashes always differ. Byte identity is the
  [reproducible-build check](#reproducible-builds)'s job (same commit, same version, two builds);
  the SLSA provenance attestation is the tamper-evidence on the published bits.
- **Two builds of one commit are byte-identical** (#2484). The settings that make them so are in
  `Directory.Build.props` and locked by `.github/scripts/tests/ReproducibleBuildSettings.Tests.ps1`;
  a generator that sorts names uses `StringComparer.Ordinal`, one that writes a source path into
  generated code maps it with `SourcePaths.Map`, and a type declares its `[LoggerMessage]` methods in
  one partial declaration (`LoggerMessageDeclarationGuardTests` (Whizbang.Generators.Component.Tests)). See
  [Reproducible builds](#reproducible-builds).
- **The fast-forward queue skip is tree-keyed and fails safe.** `ff-validated` skips the queue
  suites only for a single-PR group whose merge tree is byte-identical to a fully-green (incl.
  Quality) PR run's tree. Every uncertain path emits `skip=false` (full queue matrix) and the job
  never fails the run. Never loosen the single-PR / identical-tree / PR-run-green trio — those
  three together are what make trusting the PR run in place of the queue run sound. The queue's
  **Build** skips too, so the skip also requires the PR run's determinism manifest to be live, and
  verify-rebuild falls back to it only after re-proving the pushed tree is the PR head's. Never skip
  the queue build without both halves: a push with no manifest to read blocks the alpha (#844).
- **Two publish paths don't compete.** A push to a `release/v*` branch can publish via
  `ci.yml`'s `release-publish`, and the merge to main publishes via `release.yml` — both would target
  the same version+tag. The `release-guard` job skips `release-publish` whenever the branch has an
  **open PR into main** (the merge will publish), so a conflict fix or stabilization push to a release
  branch never spawns a competing approval-gate deployment. Only older-line hotfix branches publish on
  push; a current-line one gets a PR instead (see [Hotfixes](#hotfixes)).
- **GitHub applies `success()` to a job implicitly, unless its `if` contains a status-check
  function.** Most jobs in `ci.yml` open with `!failure() && !cancelled()` so a skipped need does not
  poison them, which also removes the implicit gate. Both publish jobs (`prerelease-publish`,
  `release-publish`) therefore **name every result they depend on**. Never collapse those back into
  an implicit gate: adding a status-check function to a plain `if` silently deletes the whole test
  gate.
- **A job below one that has a status function needs one too.** GitHub skips a job when any job
  upstream of it, however far back, was skipped, unless its own `if` has a status function. A job
  carries one because something above it can be skipped, so every job below it inherits that skip:
  v0.4457.0 published from the tested packages (which skips `repack-tested-build`) and its attach and
  merge-back jobs skipped with it, leaving a draft release and no sync PR (#2443). Give such a job
  `!cancelled()` and the result it depends on. `.github/scripts/tests/WorkflowSkippedNeeds.Tests.ps1`
  fails on any workflow job that misses it.
- **Address workflow runs by path, never by `.name`.** `ci.yml` sets a `run-name` (a `release/v*`
  push is a "release cut", a develop push "post-merge"), so no run is named plain "CI". Look runs up
  with `repos/$REPO/actions/workflows/ci.yml/runs?...`; filtering on `.name` silently matches
  nothing, and has broken two gates.
- **Develop never publishes below NuGet.** `Gate · Alpha is not below NuGet` compares the version a
  develop push is about to publish with the highest version nuget.org holds for any package in
  `.github/nuget-packages.txt` (unlisted versions included: they still exist), and refuses a lower
  one before anything is pushed; equal passes, so a re-run is fine. It exists because an abandoned
  release cut rewinds develop's computed version (#872) and nothing else notices. An unreadable feed
  fails it too. Release branches are not checked: an older-line hotfix is meant to sort lower.
- **One list of inert paths.** `.github/inert-paths.txt` is the only definition of "cannot affect the
  build or tests". `Plan · Detect changes` treats every other file as code (a PR touching only inert
  paths skips build and tests), and the queue and release reuse accept an inert-only difference
  through the same script, `.github/scripts/Test-InertDiff.ps1`. Add a path only if nothing reads it
  during build, test, analysis or versioning; `.editorconfig`, `BannedSymbols*.txt`, the signing key,
  the coverage and Sonar config and `GitVersion.yml` are code.
- **Quality derives its coverage count.** It expects one `coverage-*` artifact per suite leg,
  counting legs from the jobs list once Build succeeds. Suite legs must stay named
  `Test · <suite> / Run suite`; a finished-green set with a missing artifact fails loudly. It is split
  in two (#2068): `Analyze · Quality build` begins the scan and builds beside the suites (only where
  the scanner runs: a PR or main), and `Analyze · Quality` needs every suite, so in its own run it
  finds them finished and never waits. Its 180-minute budget is for a release PR, whose coverage comes
  from the release-branch run and may still be on its way. A new suite job must be in Quality's
  `needs` too (`Test-WhizbangTestType.ps1` checks it).
- **A `pull_request` trigger filters on the BASE branch only.** There is no head-branch filter, so a
  release PR always starts a CI run. Its jobs can yield (release-pr), but the run itself cannot be
  prevented, which is why a release PR still shows a row per yielded job.
- **`release/**` requires a pull request and the CI gate** (`Gate · CI result`, `Gate · Gitflow branch
  direction`), like `develop`. The checks are not enforced on creation, so Start Release and a hotfix
  cut can still push the new branch; every change after that arrives as a PR.
- **`main` is protected by a ruleset, not classic branch protection.** `.../branches/main/protection`
  returns 404 "Branch not protected"; the required checks are at
  `gh api repos/<owner>/<repo>/rules/branches/main`.

## Reproducible builds

**Two builds of the same commit produce byte-identical packages** (#2484): every `.nupkg` and `.snupkg`,
entry by entry, timestamps included. This is the OpenSSF `build_repeatable` and `build_reproducible`
evidence: anyone with the commit and the SDK in `global.json` can rebuild the published packages and
compare their hashes.

**The check.** `reusable-reproducible-build.yml` builds the commit twice, on two runners, from checkouts
at two different paths, builds exactly what ships (the projects behind `.github/nuget-packages.txt`, and
any project whose bin output one of them packs, such as the code fixes inside Whizbang.Generators, via
`.github/scripts/New-PackableSolutionFilter.ps1`) with the release build's frameworks at one version,
packs that build with `--no-build` as CI packs the tested build, and compares the two package sets with `.github/scripts/Compare-PackageSets.ps1`. Any difference fails
it, naming each differing entry (`content`, `timestamp`, `entry order`, or present in one build only),
and both sides of every differing entry are uploaded as `reproducible-differences-<run>` for a byte-level
look.

| Where | When | Effect of a failure |
|---|---|---|
| `ci.yml`, `Build · Reproducible build` | every push to a `release/v*` branch, at the release's version | the run fails, so no beta, rc or stable publishes from it: they require a green release-branch run |
| `reproducible-build.yml` | weekly on `develop` (Mondays 07:00 UTC), and on demand for any branch | the scheduled run fails, well before the next release branch would refuse to publish |

It does not run on pull requests or develop pushes: it is two more builds of everything that ships,
about the cost #2068 removed from every develop push, and reproducibility breaks rarely and from a
small set of causes. The weekly run finds a break within a week; a release branch cannot publish over one.

**What makes the builds identical**, each setting locked by
`.github/scripts/tests/ReproducibleBuildSettings.Tests.ps1`:

| Cause of a difference | Fix |
|---|---|
| Compiler output depending on more than its inputs | `Deterministic` (stated explicitly in `Directory.Build.props`) |
| The checkout's directory in PDBs, `CallerFilePath` and embedded sources | `ContinuousIntegrationBuild` on every CI build (`CI=true`): the repository root reads `/_/` |
| A generator writing a source file's absolute path (the message registry embedded in Whizbang.Core, whose change reached every assembly referencing Core) | the generator maps the path through the build's path map (`SourcePaths.Map`), as the compiler does |
| A generator sorting names with the build machine's culture | `StringComparer.Ordinal` in every generator sort |
| The .NET 10 logging generator (`net10.0` only) ordering two `[LoggerMessage]` declarations with one namespace and name by a per-process hash set | each type declares its log methods in one partial declaration, and a nested log class has a name unique in its namespace; `LoggerMessageDeclarationGuardTests` (Whizbang.Generators.Component.Tests) fails on a second one. The .NET 11 generator sorts by a unique key, so the guard can go with `net10.0` |
| ILRepack writing a symbol file's path, under a per-run temp folder, into each generator assembly | every generator that ILRepack merges embeds its symbols (`DebugType` `embedded`), and is merged once, in place, with them. An embedded symbol file is written from memory, so the assembly records only its file name, and its debug entry and module id are the same in two builds. That one assembly is what the tests load, what coverage reads and what the package ships, so the generator packages carry their symbols inside the assembly. A merged generator that does not embed them fails its build (`WhizbangRequireEmbeddedSymbols`, in `Directory.Build.targets`) |
| Package entries stamped with each file's write time (NuGet's default) | `DeterministicTimestamp` fixed at `2000-01-01T00:00:00Z` |

**Reproducing a release locally.** Check out the tag, install the SDK in `global.json`, write the filter
(`pwsh .github/scripts/New-PackableSolutionFilter.ps1 -OutputPath packable.slnf`), and run `dotnet build`
and then `dotnet pack --no-build` over it, each with `-c Release -p:ContinuousIntegrationBuild=true
-p:WhizbangReleaseBuild=true -p:Version=<the release version>`, then compare with the published
packages (`pwsh .github/scripts/Compare-PackageSets.ps1 -Left <yours> -Right <downloaded>`). Two inputs
outside the commit must match: the SDK, and the absence of a documentation checkout beside the
repository (the message registry generator embeds documentation links when it finds one; CI never has
one).

---

## Target frameworks

W! is developed on .NET 11 and released for .NET 10 and .NET 11 (#2134, #2135). Every package, alphas
included, carries both: the library projects under `src/` always build `net10.0;net11.0`
(`src/Directory.Build.props`), so a consumer still on .NET 10 can take any alpha. What changes with the
branch is how the tests, samples and tools build, decided in `Directory.Build.props` from the branch CI
runs on:

| Build | Tests, samples and tools | When |
|---|---|---|
| Development | `net11.0` | local builds, pull requests into develop, the merge queue, develop pushes and alphas |
| Release | `net10.0;net11.0` | pushes to `release/*` and `main`, `v*` tags, pull requests into `release/*` or `main` |

`-p:WhizbangReleaseBuild=true` (or `false`) overrides the detection, e.g. to reproduce a release
build locally. Restore always covers both frameworks, so the committed `packages.lock.json` files are
the same on every branch and locked-mode restore passes everywhere. `Build · Compile` builds every targeted
framework in one job and names them (its `test-frameworks` output), and each test suite runs one job per framework
(#2427): on a release build every suite leg, shards included, runs twice in parallel, as `Run suite (net10.0)` and
`Run suite (net11.0)`, each with `scripts/Run-Tests.ps1 -Framework` and its artifacts (TRX, coverage, hang and crash
dumps) suffixed `-net10.0` or `-net11.0`. A development build has one leg per suite, named `Run suite` as it always was.
Coverage is measured on `net11.0` alone, on every branch: `Build · Compile` names that framework (its `coverage-framework`
output, `WhizbangDevelopmentTargetFramework` in `Directory.Build.props`), and only the leg on it collects and uploads
coverage (`Run-Tests.ps1 -CoverageFramework`). A release build's `net10.0` legs run every test and upload their TRX, and
gate on their tests passing; their coverage is not collected, so Quality, Sonar, Codecov and the whole-library gate read
the one compilation develop reads. Merging both was wrong: `net10.0` compiled the library's async methods to state
machines and `net11.0` to runtime async (off since #3384), and the merged reports made the whole-library gate report a
`net11.0` line as never run on a release pull request (#2135). The two are still separate compilations, against
different framework packages. Quality expects one coverage artifact per suite (per shard), whatever its legs
(`.github/scripts/expected-coverage.jq`).
The samples target `net11.0` alone on every branch (`samples/ECommerce/Directory.Build.props`): a `-Framework` leg skips
a test project that does not target its framework, and a leg that selects only sample tests (InMemory, the Service
Bus `ecommerce` shard) gets the samples' frameworks (`sample-test-frameworks`), so it runs `net11.0` alone.
Without `-Framework`, `scripts/Run-Tests.ps1` runs every test module built for a targeted framework, the integration
modules one at a time when there are two (their two copies share one broker and database server). `setup-dotnet-retry` installs
the .NET 10 runtime beside the SDK whenever the build targets `net10.0`. A pull request into develop
also compiles `net10.0` (`Build · Compile net10.0`, no tests), so a .NET 11-only API is caught there
rather than on release day. Projects never name a framework; source generators and analyzers stay
`netstandard2.0` as Roslyn requires. The libraries build both frameworks even day to day because pack
does not rebuild: it packs the tested build, so whatever develop builds is what its alpha ships.

## Roslyn builds

The analyzers and source generators are built against two Roslyn versions (#2989), set once in
`Directory.Packages.props` (`WhizbangRoslynLatestVersion`, `WhizbangRoslynBaselineVersion`):

| Build | Roslyn | Serves | Built |
|---|---|---|---|
| Latest | 5.12 (the .NET 11.0.100 SDK) | consumers on the .NET 11 SDK; this repository's own builds and tests | every build |
| Baseline | 5.0 (the .NET 10.0.100 SDK) | consumers on any .NET 10 SDK | every build |

A compiler cannot load an analyzer built against a newer Roslyn than its own (CS8032, and the generated code is then
missing), so every package carries both: the baseline in `analyzers/dotnet/roslyn5.0/cs` and the latest in
`analyzers/dotnet/roslyn5.12/cs`, and the SDK loads the newest folder its compiler can. Each shipped Roslyn project
`src/<name>/<name>.csproj` has a twin, `<name>.RoslynBaseline.csproj`, that imports it and builds the same source against
the baseline, to `bin/RoslynBaseline/` with its lock file in `RoslynBaseline/packages.lock.json`; the project references
its twin, so building the project builds both, and its package carries both (`WhizbangPackRoslynBuilds`,
`Directory.Build.targets`). A new analyzer or generator project gets a twin the same way; `RoslynBuilds.Tests.ps1`
(script-tests) fails until it has one.

Both builds are compiled on every build, alphas included, rather than the baseline on releases only: an alpha is packed
from develop's build and consumed by projects still on the .NET 10 SDK, which could not load a latest-only package. The
compile costs a few seconds per generator, in parallel with the rest of `Build · Compile`.

The tests follow the target frameworks. The generator test suites and the build-cost benchmark set
`WhizbangRoslynFollowsFramework`: their `net11.0` build tests the latest build under Roslyn 5.12, and their `net10.0`
build, which a release build adds, compiles against Roslyn 5.0 and loads the baseline build of every generator. A release
therefore tests both builds under the compiler each serves, in the `net10.0` and `net11.0` legs it already runs, with no
extra test job.

`verify-packages` runs `.github/scripts/Test-AnalyzerPackageLayout.ps1` on every pack and publish: each package's
analyzers must sit in exactly the two versioned folders, with the same files in each, and each assembly must reference the
Roslyn its folder names. Move the latest with the SDK in `global.json`; move the baseline only when the packages stop
supporting the SDK it serves.

Each pack step is followed by `.github/scripts/Test-BuildTransitivePackageLayout.ps1` (#3391): every file a project keeps
in `buildTransitive` must be in its package, with one named `<package id>.targets` or `.props`, the only names NuGet
imports. It reads `src/`, so it runs where the packages are packed and not in `verify-packages`.

