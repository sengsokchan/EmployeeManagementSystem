# HR Platform

An HR system for a Cambodian company (employees, attendance, leave approval, payroll) built as a set of
**ASP.NET Core (.NET 8) services** on **SQL Server**: a REST + SOAP API, two microservices, an API gateway
and RabbitMQ messaging. The whole system runs on AWS and is live at https://bopta.dev (API docs: https://bopta.dev/swagger).

```mermaid
flowchart LR
    Web[Angular web app] -->|REST + JWT| GW
    Partner[Other bank systems] -->|REST / SOAP<br/>OAuth2 or Basic| GW
    GW[API Gateway<br/>YARP: routing, rate limit,<br/>correlation id] --> API
    GW --> NS
    API[HR API<br/>REST, SOAP, OAuth2 server] -->|T-SQL stored procedures| DB[(SQL Server<br/>HrLocal)]
    API -->|REST + OAuth2 client token| PS[Payroll Service<br/>salary rules]
    API -->|outbox -> events| MQ{{RabbitMQ<br/>hr.events}}
    MQ --> NS[Notification Service]
    NS -->|OAuth2 client credentials| API
    NS --> NDB[(SQL Server<br/>HrNotifications)]
    NS -->|SMTP| Mail[Mail server]
```

## What it demonstrates

| Requirement | Where |
|---|---|
| ASP.NET / .NET Core | 4 services on .NET 8: `src/HrApi`, `src/PayrollService`, `src/NotificationService`, `src/Gateway` |
| REST API | Versioned partner API `/api/partner/v1`, app API `/api/*`, OpenAPI at `/swagger` |
| SOAP API | `/soap/HrService.asmx` (WSDL `?wsdl`) - SoapCore, DataContracts, SOAP faults |
| SQL Server / T-SQL | Stored procedures with transactions, row locks, `THROW` error codes: [docs/DATABASE.md](docs/DATABASE.md) |
| OAuth2 | Token endpoint `/connect/token` (client_credentials, refresh_token), discovery, JWKS |
| JWT | RS256-signed access tokens; other services validate with the public key only |
| Basic auth | HTTP Basic client authentication for the SOAP service and partner API |
| User agents | Sign-in sessions per device (parsed User-Agent), required User-Agent for system callers |
| Microservices | Database per service, sync REST with OAuth2, async events with outbox + dead-letter queue, gateway |
| Monitoring | Prometheus, Grafana and Loki in `deploy/monitoring`: traffic, errors, speed, and which user or IP address sends each request |
| API security | Request limit per user and per IP. Page `/security` (built and tested, not on the live server yet): requests by country and IP, attack alerts, blocking: [docs/API-SECURITY.md](docs/API-SECURITY.md) |
| Quality | 82 unit tests + a 39-check end-to-end smoke test, resilience tests (service/broker outages) |
| Documentation | [API list](docs/API-LIST.md), [user manual](docs/USER-MANUAL.md), [support runbook](docs/SUPPORT-RUNBOOK.md), [development process](docs/DEVELOPMENT-PROCESS.md), [release plan](docs/RELEASE-PLAN.md) |

Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/AUTHENTICATION.md](docs/AUTHENTICATION.md).

## Run it locally

Needs Docker Desktop and PowerShell 7.

```powershell
pwsh scripts/setup-local.ps1
```

First run creates `.env` (random local secrets) and an RS256 signing key in `.local/` (both git-ignored), then starts:

| URL | What |
|---|---|
| http://localhost:5080 | API gateway (the only public entry point) |
| http://localhost:5080/swagger | HR API OpenAPI docs (try OAuth2 / Basic / Bearer from the UI) |
| http://localhost:5080/payroll-service/swagger | Payroll service docs |
| http://localhost:5080/notification-service/swagger | Notification service docs |
| http://localhost:5080/soap/HrService.asmx?wsdl | SOAP WSDL |
| http://localhost:15672 | RabbitMQ management (user/password in `.env`) |
| http://localhost:8025 | Mail inbox (emails sent by the Notification service) |

Stop: `docker compose down` (data stays in the `hr-local-sqldata` volume).

## Tests

```powershell
# unit tests (no .NET SDK needed on the machine)
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:8.0 dotnet test HrPlatform.sln
```

```powershell
# end-to-end against the running stack (test-account passwords from your local notes)
$env:ADMIN_PASSWORD="..."; $env:MANAGER_PASSWORD="..."; $env:EMPLOYEE_PASSWORD="..."
python scripts/smoke_test.py
```

## Layout

```
src/HrApi                 HR API: REST, SOAP, OAuth2 server, stored procedures, outbox
  Database/Migrations     embedded SQL scripts (tables + stored procedures), applied at startup
src/PayrollService        salary calculation microservice (versioned policy)
src/NotificationService   event consumer, notifications DB, email
src/Gateway               YARP reverse proxy, API security page
tests/                    xUnit tests per service
scripts/                  setup-local.ps1, smoke_test.py
deploy/aws/               CloudFormation, Docker Compose, Caddy and the deploy script for the live server
deploy/monitoring/        Prometheus, Grafana and Loki with their dashboards and alerts
docs/                     architecture, auth, database, API list, manuals, process
```

## Deploying to AWS

The live system is one EC2 server that runs every service with Docker Compose. Caddy provides HTTPS, only ports 80 and
443 are open, and deployments go through AWS Systems Manager instead of SSH. The same command creates the server the
first time and deploys a new version later:

```powershell
aws login
pwsh deploy/aws/deploy.ps1 -InstanceType t3.medium -Site 'hr.bopta.dev,bopta.dev'
```

The script also needs `frontend-built` and `local/sample-data` next to this repository; they are not part of it.
Costs, first setup and limits: [deploy/aws/README.md](deploy/aws/README.md).

## Deploying the HR API alone

The HR API still runs on its own (as on Cloud Run until December 2026): without `Payroll:ServiceUrl` it calculates payroll
in-process, without `Messaging:Enabled` it raises no events, and with only `Auth:SigningKey` it signs HS256 tokens.

```powershell
gcloud run deploy hr-api --source src/HrApi --region asia-southeast1
```
