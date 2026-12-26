# API list and status

All URLs are relative to the gateway (`http://localhost:5080` locally). Interactive docs: `/swagger`.
Status: **Live** = in production at bopta.dev; **Done** = built and tested on branch `feature/backend-platform`
(unit + end-to-end), not deployed yet.

Auth column: **User** = user JWT (permission noted); **Client** = OAuth2 client token or HTTP Basic with the scope; **-** = anonymous.

Every signed-in user may send 300 requests per minute to the HR API; more gets **429** with `Retry-After` (Live).

## Authentication

| Method | Path | Auth | Purpose | Status |
|---|---|---|---|---|
| POST | /api/auth/login | - | Email + password -> access JWT + refresh token | Live (refresh token: Done) |
| POST | /api/auth/refresh | - (refresh token) | Rotate refresh token, new access token | Done |
| POST | /api/auth/logout | - (refresh token) | Revoke the session | Done |
| GET | /api/auth/sessions | User | Devices signed in (from User-Agent) | Done |
| DELETE | /api/auth/sessions/{id} | User | Sign one device out | Done |
| POST | /api/auth/change-password | User | Change own password (signs out other devices) | Live |
| POST | /api/auth/forgot-password | - | Ask HR to reset password | Live |
| GET | /api/me | User | Current user and permissions | Live |
| POST | /connect/token | Client (Basic or form) | OAuth2: client_credentials, refresh_token | Done |
| GET | /.well-known/openid-configuration | - | Authorization server metadata | Done |
| GET | /.well-known/jwks.json | - | Public signing key (RS256) | Done |

## HR application API (used by the web app)

| Method | Path | Auth | Purpose | Status |
|---|---|---|---|---|
| GET | /api/dashboard | User | Counts, payroll total*, recent activity* (*HR only) | Live |
| GET/POST/PUT/DELETE | /api/employees[/{id}] | User: employees.read / .write | Employee records. DELETE, or status Inactive/Resigned, also blocks sign-in and ends all sessions | Live |
| GET | /api/employees/password-reset-requests | User: employees.write | Pending self-service reset requests | Live |
| POST | /api/employees/{id}/reset-password | User: employees.write | Temporary password (revokes sessions, notifies) | Live (+events: Done) |
| GET | /api/attendance | User | Attendance (own, or all with attendance.read) | Live |
| POST | /api/attendance/check-in, /check-out | User | Clock in/out with work mode and location | Live |
| GET/POST | /api/leave-requests | User | List / request leave | Live (+events: Done) |
| PUT | /api/leave-requests/{id}/decision | User: leave.approve.manager / .hr | Approve/reject (stored procedure, concurrency-safe) | Live (SP: Done) |
| GET/PUT | /api/leave-balances | User | Balances / set entitlement | Live |
| GET | /api/payroll | User | Payslips (own, or all with payroll.read) | Live |
| POST | /api/payroll/generate | User: payroll.write | Draft payroll via Payroll service | Live (microservice: Done) |
| PUT | /api/payroll/{id}/status | User: payroll.write | Approve / mark paid (event on Paid) | Live (+events: Done) |
| GET | /api/reports/attendance-summary | User: attendance.read | Per-employee summary (stored procedure) | Done |
| GET | /api/departments, /positions, /branches, /roles | User | Reference data | Live |
| GET | /api/notifications | User (with employee) | My notifications + unread count (Notification service) | Done |
| POST | /api/notifications/{id}/read | User | Mark as read | Done |

## Partner REST API v1 (other systems)

User-Agent header required.

| Method | Path | Scope | Purpose | Status |
|---|---|---|---|---|
| GET | /api/partner/v1/employees?department=&includeInactive= | hr.employees.read | Employee directory | Done |
| GET | /api/partner/v1/employees/{id} | hr.employees.read | One employee (with manager email) | Done |
| GET | /api/partner/v1/payslips/{code}/{year}/{month} | hr.payroll.read | Payslip (stored procedure) | Done |

## SOAP (`/soap/HrService.asmx`, WSDL `?wsdl`)

Basic or Bearer client credentials with scope `hr.soap`; User-Agent required. Namespace `http://hr-platform.local/soap/hr/v1`.

| Operation | Returns | Status |
|---|---|---|
| GetEmployee(employeeCode) | EmployeeInfo | Done |
| GetPayslip(employeeCode, year, month) | PayslipInfo (SOAP fault if none) | Done |
| GetLeaveBalance(employeeCode, year) | LeaveBalanceItem[] | Done |
| GetAttendanceSummary(from, to) | AttendanceSummaryItem[] | Done |

## Internal service APIs (not routed publicly)

| Service | Method | Path | Auth | Status |
|---|---|---|---|---|
| Payroll | POST | /api/v1/payroll/calculate | Client: payroll.calculate | Done |
| Payroll | GET | /api/v1/payroll/policy | Client: payroll.calculate | Done |

## Health

| Path | What |
|---|---|
| /api/health | HR API liveness (via gateway) |
| /health/ready | HR API readiness: database + RabbitMQ (internal) |
| /health | Payroll / Notification service (internal) |
| /gateway/health | Gateway |
