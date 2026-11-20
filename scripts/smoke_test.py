"""End-to-end smoke test of the running HR Platform (docker compose), through the API gateway.

Usage:
  set ADMIN_PASSWORD / MANAGER_PASSWORD / EMPLOYEE_PASSWORD (local test accounts), then
  python scripts/smoke_test.py [--payroll] [--base http://localhost:5080]

Partner client secrets are read from the repository's .env (created by scripts/setup-local.ps1).
--payroll also generates a December 2026 draft payroll through the Payroll microservice.
Standard library only.
"""
import argparse
import base64
import json
import os
import pathlib
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parent.parent
UA = "hr-smoke-test/1.0"
results = []


def load_env():
    env = {}
    for line in (ROOT / ".env").read_text().splitlines():
        if "=" in line and not line.startswith("#"):
            k, v = line.split("=", 1)
            env[k.strip()] = v.strip()
    return env


def call(method, path, body=None, token=None, basic=None, form=None, headers=None, ua=UA, raw=False):
    data = None
    hdrs = {"Accept": "application/json"}
    hdrs["User-Agent"] = ua or ""   # "" overrides urllib's default "Python-urllib/x.y"
    if body is not None:
        data = json.dumps(body).encode()
        hdrs["Content-Type"] = "application/json"
    if form is not None:
        data = urllib.parse.urlencode(form).encode()
        hdrs["Content-Type"] = "application/x-www-form-urlencoded"
    if token:
        hdrs["Authorization"] = "Bearer " + token
    if basic:
        hdrs["Authorization"] = "Basic " + base64.b64encode(f"{basic[0]}:{basic[1]}".encode()).decode()
    hdrs.update(headers or {})
    req = urllib.request.Request(BASE + path, data=data, method=method, headers=hdrs)
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            text = r.read().decode()
            return r.status, (text if raw else (json.loads(text) if text else None)), dict(r.headers)
    except urllib.error.HTTPError as e:
        text = e.read().decode()
        try:
            payload = text if raw else (json.loads(text) if text else None)
        except json.JSONDecodeError:
            payload = text
        return e.code, payload, dict(e.headers)


def check(name, ok, detail=""):
    results.append((name, bool(ok)))
    print(("PASS " if ok else "FAIL ") + name + (f"  [{detail}]" if detail and not ok else ""))


def login(email, password):
    status, body, _ = call("POST", "/api/auth/login", {"email": email, "password": password})
    assert status == 200, (email, status, body)
    return body


def soap(operation, inner, auth):
    envelope = f"""<?xml version="1.0" encoding="utf-8"?>
<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
<{operation} xmlns="http://hr-platform.local/soap/hr/v1">{inner}</{operation}>
</s:Body></s:Envelope>"""
    hdrs = {"Content-Type": "text/xml; charset=utf-8", "SOAPAction": f'"http://hr-platform.local/soap/hr/v1/HrService/{operation}"',
            "User-Agent": UA}
    if auth:
        hdrs["Authorization"] = "Basic " + base64.b64encode(f"{auth[0]}:{auth[1]}".encode()).decode()
    req = urllib.request.Request(BASE + "/soap/HrService.asmx", data=envelope.encode(), method="POST", headers=hdrs)
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()


def main():
    env = load_env()
    partner = ("partner-demo", env["PARTNER_DEMO_SECRET"])
    notifier = ("notification-service", env["NOTIFICATION_CLIENT_SECRET"])
    admin_pw, manager_pw, employee_pw = (os.environ[k] for k in ("ADMIN_PASSWORD", "MANAGER_PASSWORD", "EMPLOYEE_PASSWORD"))

    # ---------------------------------------------------------------- JWT + refresh tokens + sessions
    admin = login("admin@hr.local", admin_pw)
    check("login returns JWT + refresh token", admin["token"].count(".") == 2 and admin.get("refreshToken") and admin["expiresIn"] > 0)
    status, me, hdrs = call("GET", "/api/me", token=admin["token"], headers={"X-Correlation-ID": "smoke-123"})
    check("JWT accepted by /api/me", status == 200 and me["role"] == "HR Admin")
    check("gateway echoes correlation id", hdrs.get("X-Correlation-ID") == "smoke-123")
    check("no token -> 401", call("GET", "/api/me")[0] == 401)
    check("garbage token -> 401", call("GET", "/api/me", token="a.b.c")[0] == 401)

    status, pair, _ = call("POST", "/api/auth/refresh", {"refreshToken": admin["refreshToken"]})
    check("refresh rotates tokens", status == 200 and pair["refreshToken"] != admin["refreshToken"])
    status, body, _ = call("POST", "/api/auth/refresh", {"refreshToken": admin["refreshToken"]})
    check("re-using an old refresh token is rejected", status == 401)
    status, _, _ = call("POST", "/api/auth/refresh", {"refreshToken": pair["refreshToken"]})
    check("...and revokes the whole session (stolen-token protection)", status == 401)

    admin = login("admin@hr.local", admin_pw)
    status, sessions, _ = call("GET", "/api/auth/sessions", token=admin["token"], headers={"X-Refresh-Token": admin["refreshToken"]})
    current = [s for s in sessions if s["isCurrent"]] if status == 200 else []
    check("sessions list shows this device from User-Agent", current and current[0]["deviceName"].startswith("hr-smoke-test"), sessions)
    status, body, _ = call("POST", "/connect/token", form={"grant_type": "refresh_token", "refresh_token": admin["refreshToken"]})
    check("OAuth2 refresh_token grant", status == 200 and body["token_type"] == "Bearer" and body.get("refresh_token"))
    admin_refresh = body["refresh_token"]

    # ---------------------------------------------------------------- OAuth2 client credentials + discovery
    status, disc, _ = call("GET", "/.well-known/openid-configuration")
    check("discovery document", status == 200 and "client_credentials" in disc["grant_types_supported"])
    status, jwks, _ = call("GET", "/.well-known/jwks.json")
    check("JWKS publishes RS256 public key only", status == 200 and jwks["keys"] and jwks["keys"][0]["alg"] == "RS256" and "d" not in jwks["keys"][0])
    status, tok, _ = call("POST", "/connect/token", form={"grant_type": "client_credentials", "scope": "hr.employees.read"}, basic=partner)
    check("client_credentials with HTTP Basic client auth", status == 200 and tok["scope"] == "hr.employees.read")
    client_token = tok["access_token"]
    status, tok2, _ = call("POST", "/connect/token", form={"grant_type": "client_credentials", "client_id": partner[0], "client_secret": partner[1]})
    check("client_credentials with form client auth (all scopes)", status == 200 and "hr.soap" in tok2["scope"])
    check("wrong client secret -> 401 invalid_client", call("POST", "/connect/token", form={"grant_type": "client_credentials"}, basic=(partner[0], "nope"))[0] == 401)
    status, body, _ = call("POST", "/connect/token", form={"grant_type": "client_credentials", "scope": "hr.payroll.read"}, basic=notifier)
    check("scope the client does not own -> invalid_scope", status == 400 and body["error"] == "invalid_scope")
    check("password grant not offered", call("POST", "/connect/token", form={"grant_type": "password"})[1]["error"] == "unsupported_grant_type")

    # ---------------------------------------------------------------- partner REST API (scopes, Basic, User-Agent)
    status, emps, _ = call("GET", "/api/partner/v1/employees", token=client_token)
    check("partner API with client token", status == 200 and len(emps) >= 25)
    check("partner API with HTTP Basic", call("GET", "/api/partner/v1/employees/1", basic=partner)[0] == 200)
    check("partner API refuses a user token (403)", call("GET", "/api/partner/v1/employees", token=admin["token"])[0] == 403)
    check("partner API needs the scope (403)", call("GET", "/api/partner/v1/payslips/EMP001/2026/10", token=client_token)[0] == 403)
    status, slip, _ = call("GET", "/api/partner/v1/payslips/EMP001/2026/10", token=tok2["access_token"])
    check("payslip from stored procedure", status == 200 and slip["status"] == "Paid" and slip["netSalary"] > 0, slip)
    status, body, _ = call("GET", "/api/partner/v1/employees", token=client_token, ua=None)
    check("missing User-Agent -> 400", status == 400 and body["error"] == "user_agent_required")

    # ---------------------------------------------------------------- SOAP
    status, wsdl, _ = call("GET", "/soap/HrService.asmx?wsdl", raw=True)
    check("WSDL published", status == 200 and "GetPayslip" in wsdl)
    status, xml = soap("GetEmployee", "<employeeCode>EMP001</employeeCode>", partner)
    check("SOAP GetEmployee with Basic auth", status == 200 and "Lim Vannak" in xml, xml[:300])
    status, xml = soap("GetLeaveBalance", "<employeeCode>EMP001</employeeCode><year>2026</year>", partner)
    check("SOAP GetLeaveBalance (stored procedure)", status == 200 and "Annual leave" in xml, xml[:300])
    status, xml = soap("GetEmployee", "<employeeCode>NOPE</employeeCode>", partner)
    check("SOAP fault for unknown employee", status == 500 and "Fault" in xml and "was not found" in xml)
    check("SOAP without credentials -> 401", soap("GetEmployee", "<employeeCode>EMP001</employeeCode>", None)[0] == 401)
    check("SOAP client without hr.soap scope -> 403", soap("GetEmployee", "<employeeCode>EMP001</employeeCode>", notifier)[0] == 403)

    # ---------------------------------------------------------------- stored-procedure report
    status, report, _ = call("GET", "/api/reports/attendance-summary?from=2026-10-01&to=2026-10-31", token=admin["token"])
    check("attendance summary report", status == 200 and len(report["rows"]) >= 25 and report["rows"][0]["averageCheckIn"])

    # ---------------------------------------------------------------- leave flow + events + notifications
    employee = login("employee@hr.local", employee_pw)
    manager = login("manager@hr.local", manager_pw)
    start = "2027-02-15"
    status, leave, _ = call("POST", "/api/leave-requests", {"leaveType": "Annual leave", "startDate": start, "endDate": "2027-02-16",
                                                            "isHalfDay": False, "reason": "Smoke test trip"}, token=employee["token"])
    check("employee creates leave", status in (200, 201), leave)
    leave_id = leave["id"]

    # two managers' clicks at the same moment: the stored procedure lets exactly one through
    outcomes = []
    def approve():
        outcomes.append(call("PUT", f"/api/leave-requests/{leave_id}/decision", {"decision": "approve", "comment": "Enjoy"}, token=manager["token"])[0])
    threads = [threading.Thread(target=approve) for _ in range(2)]
    [t.start() for t in threads]
    [t.join() for t in threads]
    # the loser gets 400 (stored procedure saw the row change) or 403 (it already needs HR approval)
    check("concurrent approvals: exactly one succeeds", outcomes.count(200) == 1 and outcomes.count(200) + outcomes.count(400) + outcomes.count(403) == 2, outcomes)
    status, body, _ = call("PUT", f"/api/leave-requests/{leave_id}/decision", {"decision": "approve"}, token=admin["token"])
    check("HR final approval", status == 200 and body["status"] == "Approved", body)

    def notifications(user, title_part):
        for _ in range(20):
            status, body, _ = call("GET", "/api/notifications", token=user["token"])
            if status == 200 and any(title_part in n["title"] for n in body["items"]):
                return body
            time.sleep(0.5)
        return None
    check("manager notified of new request (RabbitMQ -> Notification service)", notifications(manager, "New leave request from Lim Vannak"))
    got = notifications(employee, "Leave approved /")
    check("employee notified of final approval", got and got["unread"] >= 1)
    check("notifications need a user token", call("GET", "/api/notifications", token=client_token)[0] == 403)
    try:
        with urllib.request.urlopen("http://localhost:8025/api/v1/messages?limit=50", timeout=10) as r:
            mails = json.loads(r.read())["messages"]
        check("emails delivered to the mail server", any("Lim Vannak" in m["Subject"] for m in mails) and any(
            t["Address"] == "vannak.lim@hr.local" or t["Address"] == "employee@hr.local" for m in mails for t in m["To"]))
    except Exception as exc:  # noqa: BLE001
        check("emails delivered to the mail server", False, exc)

    # ---------------------------------------------------------------- payroll through the Payroll microservice
    if ARGS.payroll:
        status, body, _ = call("POST", "/api/payroll/generate", {"periodStart": "2026-12-01", "periodEnd": "2026-12-31"}, token=admin["token"])
        check("payroll generated via Payroll service", status == 200 and (body["created"] > 0 or body["skipped"] > 0), body)

    call("POST", "/api/auth/logout", {"refreshToken": admin_refresh}, token=admin["token"])
    check("logout revokes refresh token", call("POST", "/api/auth/refresh", {"refreshToken": admin_refresh})[0] == 401)

    # ---------------------------------------------------------------- gateway rate limit (last: blocks logins for a minute)
    codes = [call("POST", "/api/auth/login", {"email": "nobody@example.com", "password": "x"})[0] for _ in range(12)]
    check("gateway rate-limits sign-in attempts (429)", 429 in codes, codes)

    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} checks passed")
    return 1 if failed else 0


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://localhost:5080")
    parser.add_argument("--payroll", action="store_true")
    ARGS = parser.parse_args()
    BASE = ARGS.base.rstrip("/")
    sys.exit(main())
