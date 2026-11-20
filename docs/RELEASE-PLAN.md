# Release plan and change log

## Timeline (for management)

| Release | Content | Status |
|---|---|---|
| 1.0 | Original HR system (recovered from Cloud Run source): employees, attendance, leave, payroll, roles | Live |
| 1.1 | Security and correctness fixes: time zone, cache expiry, leave approval rules, data exposure, CORS, error handling | Live (Cloud Run revision hr-api-00004) |
| 1.2 | Show activity / leave / reset times in Phnom Penh time | Live (Cloud Run revision hr-api-00005, 20 Nov 2026) |
| **2.0** | **Backend platform** (this branch) - see below | Done, local; ready for staging |
| 2.1 (proposed) | Front end: refresh-token handling, "My devices" page, notification bell | Planned |
| 2.2 (proposed) | Staging environment on Cloud Run for all services + CI pipeline running unit and smoke tests | Planned |

### 2.0 rollout steps (proposed)

1. Staging: deploy the four services (Cloud Run) + managed RabbitMQ (CloudAMQP or a VM) + Cloud SQL.
2. Run migrations once with `Database:ApplyMigrations=true` (additive only: new tables + procedures).
3. Create the RSA signing key in Secret Manager; register real API clients and hand secrets to partners securely.
4. Smoke test on staging; user acceptance by HR (leave + payroll month-end run).
5. Production: deploy, keep the 1.1 revision for one-click rollback
   (`gcloud run services update-traffic hr-api --to-revisions <previous>=100`).

Note: switching the signing key from HS256 to RS256 signs everyone out once; schedule outside working hours.

## Change log

### 2.0 - Backend platform
- **Authentication**: standard JWT (RS256, JWKS), rotating refresh tokens with reuse detection, device sessions
  from the User-Agent, logout, sign out other devices on password change/reset.
- **OAuth2** token endpoint (client credentials, refresh token), discovery metadata; **HTTP Basic** client auth.
- **Partner REST API v1** with scopes; **SOAP service** with WSDL.
- **T-SQL stored procedures** for payroll inputs, concurrency-safe leave decisions, refresh-token rotation, reports,
  payslips and leave balances; embedded migration runner.
- **Microservices**: Payroll service (versioned salary policy), Notification service (RabbitMQ consumer, own DB,
  bilingual English/Khmer emails), YARP API gateway (rate limiting, correlation ids).
- **Reliability**: transactional outbox, idempotent consumer, retries + dead-letter queue, HTTP resilience
  (timeouts, retries, circuit breaker), readiness checks.
- **Payroll rule change**: absent days and approved unpaid leave are now deducted (basic / 22 per day) and tax is
  5% of gross after deductions (policy `kh-2026.1`). Previously deductions were always 0.
- **Docs**: architecture, authentication, database, API list, user manual (with Khmer summary), support runbook,
  development process. 43 unit tests, 39-check end-to-end smoke test.
