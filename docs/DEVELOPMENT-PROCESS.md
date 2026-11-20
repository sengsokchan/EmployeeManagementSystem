# Development process

## Flow of a change

```mermaid
flowchart LR
    R[Request / ticket] --> A[Analysis:<br/>rules, API contract, DB impact]
    A --> D[Design note<br/>+ estimate to manager]
    D --> B[Branch feature/...]
    B --> C[Code + unit tests]
    C --> PR[Pull request:<br/>review + CI tests]
    PR --> S[Staging deploy +<br/>smoke test]
    S --> U[User acceptance<br/>by requester]
    U --> P[Production release<br/>+ release note]
    P --> H[Hand-over:<br/>API list, user manual, runbook]
```

1. **Analysis** - write down the business rule, who may do it (permission/scope), the API contract
   (request/response, error codes), and any database change. Agree it with the requester and the front-end developer.
2. **Estimate & timeline** - break into tasks, estimate, share with the manager ([RELEASE-PLAN.md](RELEASE-PLAN.md)).
3. **Branch** - `feature/<short-name>` or `fix/<short-name>` from `master`.
4. **Code** - small commits with a clear message (what and why). Database changes go in a new script under
   `src/HrApi/Database/Migrations` (never edit a released script; procedures use `CREATE OR ALTER`).
5. **Tests** - unit tests for rules (`tests/*`), extend `scripts/smoke_test.py` for new endpoints.
6. **Review** - pull request with description, screenshots for UI-visible changes, test evidence.
7. **Release** - deploy to staging, run the smoke test, user acceptance, then production with a release note and
   the rollback command written down beforehand.
8. **Hand-over** - update [API-LIST.md](API-LIST.md) (status), [USER-MANUAL.md](USER-MANUAL.md) and
   [SUPPORT-RUNBOOK.md](SUPPORT-RUNBOOK.md); walk the support team through it.

## Coding rules

- Parameterised SQL only (no string-built SQL with user input); multi-step writes in stored procedures with
  transactions and the TRY/CATCH/ROLLBACK/THROW pattern.
- Never log or return passwords, tokens or secrets; errors to clients are generic, details go to the log.
- Every endpoint checks a permission (users) or scope (clients) explicitly.
- Integration events are added through `IEventPublisher` (outbox), never by publishing to RabbitMQ directly
  from a request.
- Calls to other services use `IHttpClientFactory` + the standard resilience handler with explicit timeouts.

## Definition of done

- Builds with no warnings; all unit tests pass; smoke test passes against the local stack.
- API list, user manual and runbook updated.
- Rollback path known (previous image / Cloud Run revision; migrations are additive).

## Commands

```powershell
pwsh scripts/setup-local.ps1                     # build + start everything
docker compose up -d --build hr-api              # rebuild one service after a change
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:8.0 dotnet test HrPlatform.sln
python scripts/smoke_test.py                     # end-to-end (needs test passwords in env vars)
```
