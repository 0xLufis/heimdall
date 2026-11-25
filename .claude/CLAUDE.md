# Heimdall: instructions for Claude

Binding rules for every change are in [CONTRIBUTING.md](../CONTRIBUTING.md) and
[docs/ENGINEERING_GUIDELINES.md](../docs/ENGINEERING_GUIDELINES.md). This file adds how to test without spending most
of a session waiting for suites.

## Testing: select tests per change, a full round when changes pile up

The full suites are slow on the 15 GB dev machine (measured 2026-11-25: backend build plus tests about 4 minutes,
frontend unit tests 7 to 9 minutes, type check about 2 minutes) and must run one after another. Do not run them after
every change.

### Per change: only what the change can break

Run these while working and before each commit. State in the commit body or report which ones ran.

| Changed | Run |
| --- | --- |
| C# in `src/` or `tests/backend` | `dotnet test tests/backend/Heimdall.Backend.Tests --filter "FullyQualifiedName~<TestClass>"` for the test classes of the changed types and of their direct callers; join several with `\|`. The build inside it keeps the 0-warnings rule. |
| TypeScript or Vue in `src/frontend/web` | `bun x vitest related --run <changed files>` (tests that import them), plus `bun x vitest run <test files>` for tests that name the changed file |
| Types, props, composable signatures, `shared/` | additionally the type check: `vue-tsc -b --noEmit` |
| Python (simulators, tools, scripts, seed) | the matching test file; `just test-simulator` only for simulator logic |
| Docs only | `just docs-check` and `markdownlint-cli2` on the changed files; no code tests |
| Any code | the formatter and linter for the touched language (`just fmt-dotnet`, `fmt-frontend`, `fmt-python`); they are fast |

Finding the tests of a change:

* Search the test directories for the changed type, file or route name, not only for imports:
  `git grep -l "<Name>" tests/`. About a hundred frontend tests and several backend tests read source files as text
  (guards on file contents, docs and scripts), and `vitest related` cannot see those.
* A change to a formatter, linter or code generator configuration can break those text-reading tests anywhere: that is
  a full-round trigger (below), not a select run.
* When no test covers the change, write one; do not fall back to the full suite as a substitute.

### Full round: when enough has piled up

The record of the last full green round is `.claude/full-test-run` (local, not committed): the commit it ran on, the
date and the totals. Compare with `git diff --shortstat <that commit>..HEAD`.

Run a full round, once, when any of these holds:

* more than 10 commits, 40 files or 1,500 changed lines of code (docs do not count) since the recorded commit;
* the change is cross-cutting: `src/shared/Heimdall.Contracts`, an EF Core or Drizzle migration, the auth or tenancy
  code, dependency versions, build or test configuration, formatter or linter rules, a rename or move across projects;
* several branches were merged or rebased together (integration), before the result lands on `master`;
* a select run failed in a way that suggests wider damage;
* before a release, a tag or a deployment.

A full round is, one after another:

1. `dotnet test tests/backend/Heimdall.Backend.Tests`
2. `cd src/frontend/web && bun x vitest run --maxWorkers=2`
3. `vue-tsc -b --noEmit`
4. `just lint`, `just fmt-check`, `just docs-check`
5. `just test-simulator` when Python simulator code changed since the record

Afterwards overwrite `.claude/full-test-run` with the commit, the date and the totals (also when it failed: record
the failures and fix them before anything else lands). Several parallel work streams share one full round on the
integration branch instead of each running its own.

### Reporting

Say which select tests ran and their result, and whether a full round was due and ran. Never write "tests pass" for
suites that did not run; "not run: below the full-round threshold, last full round at `<commit>`" is the honest form.
