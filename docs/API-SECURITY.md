# API security page

Status: built and tested, not on the live server yet.

Address: `/security` (for example https://bopta.dev/security). Only an **HR Admin** can sign in.

## What it shows

Requests by country, IP address, path and time (last 15 minutes, 1 hour or 24 hours), failed sign-ins, refused requests,
server errors and the latest requests. It refreshes every 5 seconds.

## Alerts (checked every 5 seconds)

| Alert | Rule | Level |
|---|---|---|
| Password guessing | 10 failed sign-ins from one address in 5 minutes | Attack |
| Password guessing from many addresses | 50 failed sign-ins in total in 5 minutes | Attack |
| Flood | 300 requests from one address in one minute | Attack |
| Scanning | 20 requests for paths that do not exist in 5 minutes | Warning |
| No permission | 15 requests without permission in 5 minutes | Warning |
| Server errors | 10 errors (5xx) in 5 minutes | Warning |

Change the limits in `Security:Alerts` in `src/Gateway/appsettings.json`.

## Phone messages (Telegram, optional)

The gateway can message you about new alerts, automatic blocks, a service that stops or works again, and a daily summary at 08:00
Phnom Penh time. Messages are grouped, at most about one per minute. They contain IP addresses, and Telegram stores them.

1. In Telegram, open **@BotFather**, send `/newbot` and follow the steps. Keep the token secret.
2. Open your new bot and send it `hello`.
3. On the server (EC2 > Connect > Session Manager), run this and paste the token there:

```bash
sudo bash /opt/hr-platform/hr-api/deploy/aws/set-telegram.sh
```

4. On the security page, press **Send test message**.

If the token leaks, send `/revoke` to @BotFather and run the script again.

## What to do in an attack

1. Click the address in the alert and look at its requests. Is it an attack, or a user who forgot a password?
2. Click **Block** and choose a time. Prefer 1 hour: an office or a mobile network can share one address.
3. Many addresses at once? Switch on **Block attackers automatically** (30 minutes per address). It is off by default.
4. Did a sign-in succeed after many failures? Reset that user's password in Employees.

Blocks and unblocks are written to the gateway log with the admin's email, and blocks survive a restart.
The page refuses to block your own address or an internal one. Auto-block also skips addresses an admin used in the last 24 hours.

**Locked out?** On the server, remove the block list and restart the gateway:

```bash
sudo docker exec hrplatform-aws-gateway-1 rm /data/blocks.json && sudo docker restart hrplatform-aws-gateway-1
```

## Limits

- It sees API requests only. Caddy serves the website files, so those requests are not counted, and a blocked address can still open them.
- Request history is in memory: it starts again after a restart or a deployment.
- If the whole server stops, it cannot send a message. `monitor-site.ps1` on another computer covers that.
- It cannot stop a very large attack (DDoS), because that traffic has already reached the server. That needs protection in front of the
  server, such as Cloudflare or AWS WAF.
- Countries come from the free DB-IP file (`deploy/aws/get-country-file.ps1`). A VPN shows the country of the VPN.
- IP addresses are personal data. Give access only to people who need it.

[IP Geolocation by DB-IP](https://db-ip.com)
