# Deploy to AWS

One EC2 server in Singapore runs the website, all four services, SQL Server Express and RabbitMQ with Docker Compose.
Caddy provides HTTPS. Only ports 80 and 443 are open; there is no SSH, database or RabbitMQ port on the internet.

```
Browser -> Caddy (HTTPS) -> website files
                         -> Gateway -> HR API -> SQL Server, Payroll service, RabbitMQ -> Notification service
```

## Cost (Singapore, server only, checked 23 Dec 2026)

| Server type | Memory | About per month | Allowed on the AWS free plan |
|---|---|---|---|
| `c7i-flex.large` (default) | 4 GB | $71 | Yes |
| `m7i-flex.large` | 8 GB | $87 | Yes |
| `t3.medium` | 4 GB | $39 | No, paid plan only |

The disk and the fixed IP address cost a few dollars more per month. Look at the credit left, and its end date, in
**Billing and Cost Management > Credits**. On the free plan, AWS closes the account when the credit or the six months
end. On a paid plan, your card is charged instead, so create a budget alert there first.

## First deployment

1. Install AWS CLI 2.32 or newer, open a new terminal and sign in with `aws login`. No access key is needed.
2. Run `pwsh deploy.ps1` (add `-InstanceType t3.medium` on a paid plan). It prints the server's IP address and
   puts the site on a temporary address, `https://<ip-with-dashes>.sslip.io`.
3. For your own address, add a DNS record in Cloudflare: type `A`, name `hr`, the server's IP, **DNS only** (grey cloud).
   Then run `pwsh deploy.ps1 -Site hr.bopta.dev`. For more than one address, give them all every time:
   `pwsh deploy.ps1 -Site hr.bopta.dev,bopta.dev` (the record for `bopta.dev` itself has the name `@`).

## Later

- **New version:** run the same `deploy.ps1` command again, with the same `-Site`. Data and secrets are kept.
- **Pause:** `aws ec2 stop-instances --instance-ids <id> --region ap-southeast-1`. The disk and IP address still cost a
  little. Start again with `start-instances`; the services start by themselves.
- **Commands on the server:** `aws ssm start-session --target <id>` (needs the Session Manager plugin), or
  **EC2 > Connect > Session Manager** in the console.
- **Remove everything:** delete the `hr-platform` stack in CloudFormation after emptying its bucket. This deletes the data.
- **Alerts on your phone:** run `sudo bash /opt/hr-platform/hr-api/deploy/aws/set-telegram.sh` on the server.
- **Countries on the security page:** run `pwsh get-country-file.ps1` once, then deploy. See [API-SECURITY.md](../../docs/API-SECURITY.md).

## Know before you share it

- The database starts with the public demo accounts and passwords from `seed.sql`, and generated sample data. Anyone who
  knows them can sign in as HR Admin. Never enter real employee data; change the admin password after the first sign-in.
- Emails are not sent (no mail server is configured). In-app notifications work.
- There is no automatic backup. That is acceptable for a demo only.
- The services use the SQL Server `sa` login. A real system needs a separate login with fewer rights.
