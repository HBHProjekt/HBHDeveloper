# HBH Developer

A virtual colleague that works the IT tickets of **HBHApp** and the **HBH Virtual Workforce**. It has its
own desk in the Virtual Office, but runs on its own: it can repair the workforce while the workforce is down.

## What it does

1. Takes the most urgent ticket of the triage and development queues that waits for IT
   (`GET /api/support/handoff`), or work given to it in the Virtual Office.
2. Has an AI write the change in fresh copies of both repositories.
3. Builds it and runs all tests itself. Failures go back to the AI, up to 5 rounds.
4. Has a second, independent AI turn review the change.
5. **Pushes to `main`** (which deploys it) and closes the ticket, or **asks a person**.

## Push or ask

[`guidelines/GUIDELINES.md`](guidelines/GUIDELINES.md) holds the rules in words: aligned repairs and
upgrades are done, anything that changes how something works, removes something or steers people or agents
differently is asked. **Change that file to change its judgement.**

A change is pushed without a person only when all three agree:

| Who | Says |
| --- | --- |
| The author (AI) | it is a repair or an upgrade |
| The reviewer (AI, separate conversation, cannot edit) | push |
| The fixed rules (`Guard.cs`, `protected` in [`developer.json`](developer.json)) | nothing protected is touched |

The fixed rules look only at the change and no AI can overrule them: removed files, addresses or access
checks, weakened tests, the database, permissions, settings, builds, deployments, dependencies, the agents'
YAML, anything that looks like a secret, and large changes always go to a person.

Questions appear on the task in the Virtual Office and notify the workforce managers. Answer with
**Approve and push**, **Reject**, or in your own words. Meanwhile it goes on with other tickets.

## Install on a PC

Needs git with a login that may push to both repositories, the .NET 10 SDK, `GITHUB_PACKAGES_TOKEN` in the
user's environment, a signed-in Claude Code, and an HBHApp API key with the scopes `virtualworkforce.agent`,
`support.read` and `support.write`.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

It checks everything before it starts anything. Run it again to update; `-NewKey` replaces the key;
`scripts\uninstall.ps1` removes it. `HBHDeveloper.exe check full` also builds and tests both repositories.

Everything lives in `%USERPROFILE%\HBHDeveloper`: `logs`, `state.json`, its own clones in `repos`, work in
`work`. Your own checkouts are never touched.

- **Pause:** create an empty file named `PAUSE` there. Running work and answers still finish.
- **Settings of this PC:** `developer.local.json` there, same shape as `developer.json`, only what differs.

## Changing the AI provider

Implement `ICodingBackend` (`Backend.cs`), add it to `ICodingBackend.Create` and name it in `developer.json`.
A backend gets a prompt, a folder and an answer schema. Tickets, builds, tests, git, rules and reporting do not change.

## Safety, and what it does not cover

- The AI has file tools only: no shell, no web, nothing outside the job's folder. It never sees a key; the
  package token exists only while packages of the untouched code are restored.
- Ticket text is passed as data, and git hooks and `.git` files in the workplace are ignored.
- **Tests run the new code before anybody has reviewed it, under this Windows account.** A separate account or
  machine for the developer would contain that; it is the next step if tickets ever come from outside the company.
- It opens screenshots, PDFs and text files of a ticket. **They go to the AI provider with whatever was on the
  reporter's screen.** Other kinds of files (Office, video) it only sees by name.
- It cannot create database migrations or watch the deployment. It says so or asks.

## Code

`Service` (the loop, restarts, limits) → `JobRunner` (one job) → `ICodingBackend`, `Verifier`, `Guard`, `Workspace` (git), `IHub` (HBHApp).
`dotnet test` plays whole jobs against a real git remote in a temporary folder with a played hub and AI.
