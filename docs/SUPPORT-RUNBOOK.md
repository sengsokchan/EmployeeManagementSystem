# Support runbook (hand-over to the support team)

## Health checks

| Check | Healthy |
|---|---|
| `GET /gateway/health` | `{"status":"ok"}` |
| `GET /api/health` | HR API up |
| HR API `GET /health/ready` (internal) | `database: up`, `messaging: up` (`degraded` = RabbitMQ down, events queue in the outbox) |
| Payroll / Notification `GET /health` | `ok`; Notification `degraded` = not connected to RabbitMQ |
| `docker compose ps` | all containers `Up`, SQL and RabbitMQ `healthy` |

## Following one request

Every response has an `X-Correlation-ID` header. Ask the user for the time (or the id from browser dev tools), then:

```powershell
docker compose logs gateway hr-api notification-service --since 30m | Select-String "<correlation id>"
```

## Common incidents

| Symptom | Likely cause | Action |
|---|---|---|
| "Payroll service is unavailable" on Generate | Payroll container down / slow | `docker compose ps payroll-service`; `docker compose restart payroll-service`; user retries (nothing was created) |
| No emails / notifications | RabbitMQ or Notification service down | Check `/health/ready` (`messaging`) and the Notification `/health`. Events wait in `dbo.OutboxMessages` and are sent automatically after recovery |
| Unsent events piling up | Broker unreachable or credentials changed | `SELECT COUNT(*), MAX(LastError) FROM OutboxMessages WHERE SentAt IS NULL` |
| Messages in `notification-service.events.dlq` | An event failed 3 times (bad data or HR API unreachable) | RabbitMQ UI -> Queues -> dlq -> Get messages; fix the cause, then use **Move messages** (shovel) back to `notification-service.events` |
| Emails "Failed" | SMTP problem | `SELECT TOP 20 Title, EmailStatus, EmailError FROM HrNotifications.dbo.Notifications ORDER BY Id DESC` |
| User "signed out for security reasons" | Refresh-token reuse detected | Audit log "Refresh token reuse detected" shows device/IP; if not the user, reset their password |
| Account locked | 10 failed sign-ins | HR Admin -> Employees -> Reset password |
| Partner gets 400 `user_agent_required` | Integration sends no User-Agent | Ask them to send e.g. `User-Agent: core-banking/4.2` |
| Partner gets 401 `invalid_client` / 403 | Wrong secret / missing scope | `SELECT ClientId, Scopes, IsActive, LastUsedAt FROM ApiClients` |
| 429 at sign-in | Gateway rate limit (10/min per IP) | Wait a minute; if a whole office shares one IP, raise `RateLimits:AuthPerMinute` |

## Managing API clients

Clients are configured in `Bootstrap:ApiClients` (secrets from the environment / secret store) and synced at startup.
To rotate a secret: change it in the secret store, restart the HR API, give the new secret to the partner.
To disable: `UPDATE ApiClients SET IsActive = 0 WHERE ClientId = '...'` (takes effect on the next token request;
already issued tokens expire within 30 minutes).

## Signing key rotation

Replace `.local/jwt-private.pem` (production: the secret store) and restart the HR API. All users must sign in
again; services pick up the new public key from the JWKS automatically.

## Backups

The local database lives in the Docker volume `hr-local-sqldata`. Backup:

```powershell
docker exec hrp-sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "<SA_PASSWORD>" -C -Q "BACKUP DATABASE HrLocal TO DISK='/var/opt/mssql/hrlocal.bak' WITH INIT"
```
