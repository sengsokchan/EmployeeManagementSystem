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
| 429 "Too many requests" after sign-in | One user sent more than 300 requests in a minute (HR API, `RateLimits:UserPerMinute`, 0 = off) | See "A user account sends spam or is stolen" |

## A user account sends spam or is stolen

1. **Find who**: Grafana -> **Who uses the API** shows the user, IP address, API address and answer. Without Grafana: the audit list ("Too many requests") or the HR API log. Both show the user id and IP address, at most once per user every 10 minutes.

   ```powershell
   docker compose logs hr-api --since 30m | Select-String "requests in a minute"
   ```
2. **Stop it**: Employees -> **Deactivate**. Sign-in is blocked and all sessions end at once. If the person must keep working, use
   **Reset password** instead, and give them the new password in person.
3. **Check** the audit list for what the account changed, and correct it.
4. **Give access back**: Edit -> status **Active**, then **Reset password**. Do not skip the reset: the old password would work again.

Status Inactive or Resigned blocks sign-in; Active or OnLeave does not. HR Admins cannot deactivate themselves.
Limit: the Notification service checks only the token's signature, so an old token can still read that person's own notifications
until it expires (60 minutes at most). The per-user request limit does not cover that service either.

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
