# VersoPDF: rules for contributors and coding agents

VersoPDF is a PDF reader for Windows 11: pdf.js in WebView2 for display and editing, qpdf for writing. Read `ARCHITECTURE.md` before changing code. It holds the rules that span the code, the trust boundaries, facts about the dependencies and the alternatives already rejected. For everything else, the code and the tests are the reference.

## Priorities

- Never lose or damage the user's file: writing goes through the safe-writing rules (`S6`), and no request is silently dropped (`F5`).
- Security: requirements `S1`–`S7`, `D1` and `D2`, described in `ARCHITECTURE.md`.
- Performance is essential. Add nothing to the startup or document-open path, and defer whatever can be deferred.

## Tests

- Tests assert requirements, identified by IDs (`F1`–`F32`, `S1`–`S7`, `D1`–`D3`): a `[Trait("Req", "…")]` attribute and a test ID such as `E-F5-19` in the name and the comment.
- **Rule #1: never modify, rewrite, weaken or delete an existing test.** This covers its assertions, its scope, the setup and the shared fakes and helpers that decide what it checks, and its skip conditions. A regression hidden by an edited test is the worst outcome. There are only two exceptions, and the maintainer approves each one before the change:
  - The desired behaviour changed. Present the old and the new behaviour, the pros and cons of each, and the reason for the option you recommend.
  - The code was refactored. Show that the behaviour did not change.
- Anyone, human or agent, who thinks an existing test must change stops and reports it: which test, why, and where its coverage moves. Do not edit the test. Adding tests is always allowed. A change to the harness only that cannot change a verdict (timeouts, cleanup, parallelism) is stated explicitly.
- A test that fails intermittently is a defect, of the code or of the test, until its cause is found. Never retry it automatically, and never take a green rerun as an explanation. If the test is useful, make it stable; if it cannot be stable, rewrite or delete it, as rule #1 allows.
- Test first: the new test fails on the current code for the stated reason, then the fix makes it pass.
- `./build.ps1 test` runs the unit and integration tests, `./build.ps1 test-e2e` the end-to-end suite, and `./build.ps1 test-all` everything plus the package. The end-to-end suite needs no manual action, and its windows never appear on the desktop.
- Report the real output of the commands. Never claim something works without it.

## Conventions

- Code, identifiers, comments and commit messages are in English.
- Comments are terse and cite requirement IDs (`F21`, `S1`), never section numbers. Rationale goes into `ARCHITECTURE.md` if it spans the code or explains a dependency; otherwise it goes into the commit message.
- Format code normally: one attribute, statement or declaration per line. Size is not a criterion: never pack code or tests to save lines.
- Dependencies: compare the options, use the latest stable version and no deprecated API. Downloads are pinned by SHA-256 in `deps.json`.
