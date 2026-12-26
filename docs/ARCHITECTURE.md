# Architecture

## Services

| Service | Port (internal) | Owns | Talks to |
|---|---|---|---|
| **Gateway** (YARP) | 5080 (public) | routing, rate limits, correlation ids | all services |
| **HR API** | 5088 | `HrLocal` database: employees, attendance, leave, payroll, users, OAuth2 clients, refresh tokens, outbox | SQL Server, Payroll service (REST), RabbitMQ (publish) |
| **Payroll service** | 5090 | salary policy (versioned config) - stateless | - |
| **Notification service** | 5092 | `HrNotifications` database: notifications, processed message ids | RabbitMQ (consume), HR API partner API (REST), SMTP |

Each service is its own .NET project with its own Dockerfile and can be deployed and scaled separately.
No service reads another service's database.

## Communication

**Synchronous (REST + OAuth2)**
- HR API -> Payroll service: `POST /api/v1/payroll/calculate` with a client token (`client_id=hr-api`,
  scope `payroll.calculate`). The call has retries, a per-attempt timeout, a total timeout of 10 s and a circuit
  breaker (`Microsoft.Extensions.Http.Resilience`). If the Payroll service is down the user gets
  HTTP 503 "No payroll was created" - payroll is never half-generated or calculated with different rules.
- Notification service -> HR API: `GET /api/partner/v1/employees/{id}` using the OAuth2 **client credentials**
  grant (`notification-service`, scope `hr.employees.read`), token cached until shortly before expiry.

**Asynchronous (RabbitMQ)**
- Topic exchange `hr.events`; routing keys `leave.requested`, `leave.decided`, `payroll.paid`,
  `employee.created`, `employee.password-reset`.
- **Transactional outbox**: the HR API writes the event to `dbo.OutboxMessages` right after the business
  change; a background worker publishes it with publisher confirms and marks it sent. If RabbitMQ is down the
  user's action still succeeds and events are delivered when it comes back (tested: delivered ~12 s after restart).
- **Consumer** (Notification service): manual ack after processing; idempotent by message id
  (`ProcessedMessages` primary key, same transaction as the notifications); 3 retries with back-off, then the
  message goes to the dead-letter queue `notification-service.events.dlq` for a person to inspect.
- Events never contain passwords; the welcome email tells the employee HR will give the temporary password in person.

## Security

See [AUTHENTICATION.md](AUTHENTICATION.md). In short: the HR API is the authorization server; it signs JWTs with an
RSA private key; every other service validates tokens with the public key from `/.well-known/jwks.json`, so no
service except the HR API holds a signing secret.

## Data

The HR database keeps the original schema; new features were added with versioned scripts in
`src/HrApi/Database/Migrations` applied by `DatabaseMigrator` (tracked in `dbo.SchemaVersions`, checksummed;
stored-procedure scripts are repeatable). See [DATABASE.md](DATABASE.md).

## Observability

- The gateway assigns an `X-Correlation-ID` (or keeps a sane one from the caller), returns it in the response and
  forwards it; the HR API stores it with each outbox event and the Notification service logs it, so one request
  can be followed across services.
- Health: `GET /api/health` (liveness), `GET /health/ready` on the HR API (database + RabbitMQ),
  `GET /health` on each microservice, `GET /gateway/health`.

- Request log: the HR API sends one record per request (who, IP address, device, API address, answer, time) to Loki with
  OpenTelemetry; Grafana shows it on "Who uses the API". Kept 7 days, because it holds personal data. No bodies, query strings
  or tokens. If Loki is down, records are dropped and requests are not affected. Sign-ins that the gateway refuses, and calls to
  the Notification service, are not in it. Setting: `AccessLog:Endpoint` (empty = off).

## Trade-offs (deliberate)

- **User tokens in the Notification service** are validated by signature and expiry only; the HR API additionally
  checks the security stamp and idle timeout on every call. Access tokens are short-lived (60 min), which limits the gap.
- **One SQL Server instance, two databases** locally to save memory; in production each database can move to its own server.
- **Payroll rules are duplicated** in the HR API (`LocalPayrollCalculator`) so the HR API can still run alone on
  Cloud Run. Unit tests assert both give the same numbers.
