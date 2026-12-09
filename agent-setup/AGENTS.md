# Agent instructions for this repo

This is the project instruction file of the code repo. `CLAUDE.md` at the repo root
points here, so an agent that just cloned the code repo reads it before anything else.
There is no other `AGENTS.md` in this repo. It is for an agent that may not have the
vault open. The vault is `eagle-eyes-doc`, cloned beside this repo. Its laws live in
the vault's `agent-setup/RULES.md` (not in this folder). If that file is present, read it
before the first edit.
Where this file and `RULES.md` disagree, `RULES.md` wins. The commit-message
section below is copied in full, so this file is enough when the vault is absent.

Build, test, and the folder layout are in `README.md`. Do not copy them here.

## Laws that still bind when the vault is not cloned

- **No person's name, no partner company's name, no customer name, and no site address.**
  Not in code, a comment, a commit message, an example, or a search command kept as
  evidence. Say "the owner", "the customer", and "the partner's VMS". Camera makers
  stay: Dahua and Hikvision are product facts. A third-party license header stays.
  In anything committed, write `~/`, not a home path that carries an account name.
- **No secret.** Never commit a private key, a certificate, a password, or a token,
  including a self-signed test key. Camera and broker logins come from environment
  variables or `dotnet user-secrets`.
- **This repo is worked, committed, and pushed on `dev` only.** Remote `main` does not
  share history with `dev`. Never merge or rebase onto it, and never push it.
  Never force-push unless the owner asked for that rewrite. Read `git ls-remote`
  before a push. If the remote has moved, stop.
- **Stage finished paths by name.** `git add -A` while another agent is writing
  captures half-finished files. A subagent that was handed a slice of the work does
  not commit, push, checkout, or branch. The session does that.
- **Keep a comment that states a constraint. Do not ban comments.** A comment that
  excuses a workaround gets copied by the next agent. Delete the shortcut, or replace
  the excuse with a test that fails if the shortcut comes back.
- **A measurement on the development machine does not prove Windows.** The WPF client
  compiles here and does not run here. Do not call a macOS or Linux result a Windows pass.

## Commit messages

This repo uses [Conventional Commits](https://www.conventionalcommits.org/). The vault uses the
same subject line. Commits already on `dev` stay as written. This does not ask for a history
rewrite.

- **Subject:** `type(scope): subject`
- **`type`** is one of `feat`, `fix`, `docs`, `test`, `refactor`, `build`, `ci`, `chore`.
- **`scope`** is the area when the change sits in one: `client`, `service`, `data`, `core`,
  `contracts`, `events`, `ci`, `docs`. Leave the scope out when the change spans several.
- **`subject`** is imperative, lowercase, with no trailing period.
- A body is a blank line later, and it says why. Skip it when the subject is the whole story.
- No person's name, no partner, no customer, no site address, and no secret in the subject or
  the body. Write `~/`, not a home path.

### Enforcement

Setup "No-coding-agent for Co-authored-by by any coding Agent". After a clone, run
`git config core.hooksPath .githooks`. The `commit-msg` hook rejects a new commit whose
`Co-authored-by` line credits a coding agent. No bot credit in the commit message.
Commits that already have the line stay as written.

```
fix(events): compare stored timestamps at microsecond precision

The Windows job kept six digits and the assertion compared seven.
```

## Shape of this repo

- `client/EagleEyes.Client` is the WPF app. It references `backend/EagleEyes.Core` and
  `backend/EagleEyes.Contracts` only, so there is one schema. It does not reference
  Service or Data.
- `backend/` holds Service, Data, Core, and Contracts. Tests and tools stay at the repo root.
- A `PackageReference` carries no `Version`. Versions live in `Directory.Packages.props`.
- `EagleEyes.sln` and `EagleEyes.NonWindows.slnf` are edited by the session that owns
  the solution, not by a subagent that was handed a few files.

## Proof

On a non-Windows host, the checks an agent can run are in `README.md`:
`dotnet test EagleEyes.NonWindows.slnf` and `dotnet build EagleEyes.sln`.
The second command compiles the client. It does not launch it.
The Windows gate is the `windows` job in `.github/workflows/ci.yml`.
