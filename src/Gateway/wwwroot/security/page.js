"use strict";
const $ = id => document.getElementById(id);
const KEY = "security-token", REFRESH = "security-refresh", IDLE = 15 * 60 * 1000;
let token = sessionStorage.getItem(KEY), minutes = 60, country = null, ip = null, paused = false, timer = 0, lastAction = Date.now(), run = 0;

// Text from requests (paths, browsers) comes from strangers: it is only ever added as text, never as HTML.
function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(props)) name === "on" ? node.addEventListener("click", value) : name.includes("-") ? node.setAttribute(name, value) : node[name] = value;
  node.append(...children.filter(c => c !== null && c !== undefined));
  return node;
}
const number = value => value.toLocaleString("en");
const clock = (value, seconds = true) => new Date(value).toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit", second: seconds ? "2-digit" : undefined });
const dateTime = value => new Date(value).toLocaleString("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
const names = new Intl.DisplayNames(["en"], { type: "region" });
function countryName(code) {
  if (code === "Private") return "Internal network";
  if (!code || code.length !== 2) return "Unknown";
  try { return `${names.of(code)} (${code})`; } catch { return code; }
}
function table(headers, rows, empty) {
  if (!rows.length) return el("p", { className: "muted", textContent: empty });
  return el("table", {}, el("thead", {}, el("tr", {}, ...headers.map(h => el("th", { textContent: h.replace("#", ""), className: h.startsWith("#") ? "num" : "", scope: "col" })))),
    el("tbody", {}, ...rows.map(cells => el("tr", {}, ...cells.map((c, i) => c instanceof HTMLTableCellElement ? c
      : el("td", { className: headers[i].startsWith("#") ? "num" : "" }, typeof c === "number" ? number(c) : c ?? ""))))));
}
const link = (text, action) => el("button", { className: "link", type: "button", textContent: text, on: action });
const cell = (className, ...children) => el("td", { className }, ...children);

async function call(path, options = {}) {
  const response = await fetch(path, { ...options, headers: { ...(token && { Authorization: `Bearer ${token}` }), ...(options.body && { "Content-Type": "application/json" }) } });
  const body = response.status === 204 ? null : await response.json().catch(() => null);
  if (!response.ok) throw Object.assign(new Error(body?.message ?? `The server answered ${response.status}.`), { status: response.status });
  return body;
}
function notice(text) { $("notice").textContent = text; $("notice").hidden = !text; }

function showSignIn(message = "") {
  clearTimeout(timer); run++; token = null; sessionStorage.removeItem(KEY); sessionStorage.removeItem(REFRESH);
  $("app").hidden = true; $("signin").hidden = false; $("signin-error").textContent = message;
}
$("signin-form").addEventListener("submit", async event => {
  event.preventDefault();
  $("signin-error").textContent = "";
  try {
    const result = await call("/api/auth/login", { method: "POST", body: JSON.stringify({ email: $("email").value, password: $("password").value }) });
    if (result.mustChangePassword) return showSignIn("Change your password on the main website first.");
    if (result.user.role !== "HR Admin") return showSignIn("Only HR Admin can use this page.");
    token = result.token; sessionStorage.setItem(KEY, token); sessionStorage.setItem(REFRESH, result.refreshToken ?? ""); $("password").value = ""; lastAction = Date.now();
    refresh();
  } catch (error) { $("signin-error").textContent = error.message; }
});
$("signout").addEventListener("click", async () => { try { await call("/api/auth/logout", { method: "POST", body: JSON.stringify({ refreshToken: sessionStorage.getItem(REFRESH) ?? "" }) }); } catch { } showSignIn(); });

async function refresh() {
  clearTimeout(timer);
  const mine = ++run;
  // Loading data counts as activity for the server, so an unattended page must stop by itself.
  if (Date.now() - lastAction > IDLE) return showSignIn("You were signed out because the page was not used for 15 minutes.");
  try {
    const query = new URLSearchParams({ minutes });
    if (country) query.set("country", country);
    if (ip) query.set("ip", ip);
    const data = await call(`/api/security/overview?${query}`);
    if (mine !== run) return;
    $("signin").hidden = true; $("app").hidden = false;
    render(data); notice("");
  } catch (error) {
    if (mine !== run) return;
    if (error.status === 401 || error.status === 403) return showSignIn(error.message);
    if ($("app").hidden) return showSignIn(error.message);
    notice(`The numbers below are old: ${error.message}`);
  }
  if (!paused) timer = setTimeout(refresh, 5000);
}

async function act(work) { try { await work(); await refresh(); } catch (error) { error.status === 401 ? showSignIn(error.message) : alert(error.message); } }
function askBlock(address, reason = "") {
  $("dialog-ip").textContent = address; $("dialog-reason").value = reason; $("block-dialog").returnValue = ""; $("block-dialog").showModal();
}
$("block-dialog").addEventListener("close", () => {
  if ($("block-dialog").returnValue !== "block") return;
  const body = JSON.stringify({ ip: $("dialog-ip").textContent, minutes: Number($("dialog-minutes").value), reason: $("dialog-reason").value });
  act(async () => { await call("/api/security/blocks", { method: "POST", body }); $("block-ip").value = ""; });
});
const unblock = address => act(() => call(`/api/security/blocks/${encodeURIComponent(address)}`, { method: "DELETE" }));
$("block-form").addEventListener("submit", event => { event.preventDefault(); askBlock($("block-ip").value.trim()); });
$("autoblock").addEventListener("change", event => act(() => call("/api/security/auto-block", { method: "PUT", body: JSON.stringify({ enabled: event.target.checked }) })));
$("phone-test").addEventListener("click", () => act(async () => { await call("/api/security/test-message", { method: "POST" }); alert("Sent. Look at your phone."); }));
$("pause").addEventListener("click", () => { paused = !paused; $("pause").textContent = paused ? "Continue" : "Pause"; refresh(); });
for (const button of document.querySelectorAll("[data-minutes]")) button.addEventListener("click", () => { minutes = Number(button.dataset.minutes); refresh(); });
for (const type of ["pointerdown", "keydown"]) document.addEventListener(type, () => { lastAction = Date.now(); });
function filter(newCountry, newIp) { country = newCountry; ip = newIp; refresh(); }

function render(data) {
  const t = data.traffic, blocked = new Set(data.blocks.map(b => b.ip));
  $("updated").textContent = `Updated ${clock(t.now)}${paused ? " (paused)" : ""}`;
  for (const b of document.querySelectorAll("[data-minutes]")) b.setAttribute("aria-pressed", Number(b.dataset.minutes) === minutes);
  $("chips").replaceChildren(...[country && link(`Country: ${countryName(country)} ✕`, () => filter(null, ip)), ip && link(`Address: ${ip} ✕`, () => filter(country, null))].filter(Boolean));
  $("autoblock").checked = data.autoBlock;
  $("autoblock-text").textContent = `Block attackers automatically (${data.autoBlockMinutes} minutes)`;
  $("phone").textContent = data.phoneMessages ? "Phone messages: on" : "Phone messages: off"; $("phone-test").hidden = !data.phoneMessages;
  $("country-note").textContent = data.countriesAvailable ? "Click a country to see only its addresses." : "The country file is not installed, so countries are unknown.";

  const alerts = data.alerts.slice(0, 20);
  $("alerts").replaceChildren(...(alerts.length ? alerts.map(a => el("div", { className: "alert" },
    el("span", { className: `state ${a.active ? a.severity : ""}`, textContent: a.active ? (a.severity === "critical" ? "Attack" : "Warning") : "Ended" }),
    el("span", { textContent: a.message }),
    a.ip && link(a.ip, () => filter(null, a.ip)), a.country && el("span", { className: "muted", textContent: countryName(a.country) }),
    el("span", { className: "muted", textContent: `${dateTime(a.firstSeen)} to ${clock(a.lastSeen, false)}` }), el("span", { className: "grow" }),
    a.ip && (a.blocked ? el("span", { className: "muted", textContent: "Blocked" }) : a.ip !== data.yourIp && el("button", { textContent: "Block", on: () => askBlock(a.ip, a.message) })) || null))
    : [el("span", { className: "state good", textContent: "No signs of an attack" })]));

  $("tiles").replaceChildren(...[["Requests", t.totals.total], ["IP addresses", t.addressCount], ["Failed sign-ins", t.totals.failedSignIns], ["Refused (4xx)", t.totals.refused],
    ["Server errors (5xx)", t.totals.errors], ["Blocked requests", t.totals.blocked]].map(([name, value]) => el("div", { className: "tile" }, el("b", { textContent: number(value) }), el("span", { textContent: name }))));
  chart(t);

  const most = Math.max(1, ...t.countries.map(c => c.requests));
  $("countries").replaceChildren(table(["Country", "", "#Requests", "#Addresses", "#Refused", "#Failed sign-ins"], t.countries.map(c => {
    const bar = el("span", { className: "bar" }); bar.style.width = `${100 * c.requests / most}%`;
    return [link(countryName(c.country), () => filter(c.country, null)), cell("barcell", bar), c.requests, c.addresses, c.refused, c.failedSignIns];
  }), "No requests in this time."));
  $("paths").replaceChildren(table(["Path", "#Requests"], t.paths.map(p => [cell("path", p.path), p.requests]), "No requests in this time."));
  $("addresses").replaceChildren(table(["IP address", "Country", "#Requests", "#Refused", "#Failed sign-ins", "#Errors", "#Blocked", "Last seen", ""], t.addresses.map(a => {
    const real = !a.ip.startsWith("(");
    return [real ? link(a.ip, () => filter(country, a.ip)) : a.ip, countryName(a.country), a.total, a.refused, a.failedSignIns, a.errors, a.blocked, clock(a.lastSeen),
      a.ip === data.yourIp ? el("span", { className: "muted", textContent: "You" }) : blocked.has(a.ip) ? el("button", { textContent: "Unblock", on: () => unblock(a.ip) })
        : real && a.country !== "Private" ? el("button", { textContent: "Block", on: () => askBlock(a.ip) }) : ""];
  }), "No requests in this time."));
  $("blocks").replaceChildren(table(["IP address", "Country", "Reason", "Blocked by", "Until", ""], data.blocks.map(b =>
    [b.ip, countryName(b.country), cell("path", b.reason), b.by, b.until ? dateTime(b.until) : "Removed by hand", el("button", { textContent: "Unblock", on: () => unblock(b.ip) })]), "No address is blocked."));
  $("recent").replaceChildren(table(["Time", "IP address", "Country", "Request", "#Status", "#Time (ms)", "Browser or program"], t.recent.map(r =>
    [clock(r.time), link(r.ip, () => filter(country, r.ip)), countryName(r.country), cell("path", `${r.method} ${r.path}`), r.blocked ? "Blocked" : String(r.status), r.ms, el("td", { className: "agent", textContent: r.agent || "(not given)", title: r.agent })]), "No requests yet."));
}

const series = [["ok", "Succeeded", 1], ["refused", "Refused (4xx)", 2], ["errors", "Server errors (5xx)", 3]];
$("legend").append(...series.map(([, name, n]) => el("span", {}, el("i", { className: `k${n}` }), name)));
function svg(tag, attributes, text) {
  const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [name, value] of Object.entries(attributes)) node.setAttribute(name, value);
  if (text !== undefined) node.textContent = text;
  return node;
}
function chart(t) {
  const width = Math.max(300, $("chart").clientWidth), height = 210, left = 44, bottom = 22, top = 10, plot = height - bottom - top;
  const points = t.timeline, highest = Math.max(4, ...points.map(p => p.ok + p.refused + p.errors));
  const unit = 10 ** Math.floor(Math.log10(highest / 4)), step = Math.max(1, [1, 2, 5, 10].map(m => m * unit).find(s => s * 4 >= highest)), max = step * 4;
  const y = value => top + plot * (1 - value / max), slot = (width - left) / points.length, thick = Math.min(24, Math.max(2, slot - 2));
  const root = svg("svg", { viewBox: `0 0 ${width} ${height}`, role: "group", "aria-label": "Requests over time" });
  for (let i = 0; i <= 4; i++) root.append(svg("line", { class: "g", x1: left, x2: width, y1: y(i * step), y2: y(i * step) }), svg("text", { x: left - 7, y: y(i * step) + 4, "text-anchor": "end" }, number(i * step)));
  const every = Math.ceil(points.length / Math.max(2, Math.floor((width - left) / 90)));
  const label = p => `${clock(p.time, false)}${t.stepMinutes > 1 ? ` (${t.stepMinutes} minutes)` : ""}\nSucceeded: ${number(p.ok)}\nRefused: ${number(p.refused)}\nServer errors: ${number(p.errors)}`;
  points.forEach((p, i) => {
    const x = left + i * slot + (slot - thick) / 2, parts = series.filter(([k]) => p[k] > 0);
    let base = 0;
    parts.forEach(([k, , n], index) => {
      const low = y(base), high = y(base += p[k]), last = index === parts.length - 1;
      const h = Math.max(1, low - high - (index ? 2 : 0)), r = last ? Math.min(4, thick / 2, h) : 0, from = high + h;
      root.append(svg("path", { class: `f${n}`, d: `M${x},${from}V${high + r}Q${x},${high} ${x + r},${high}H${x + thick - r}Q${x + thick},${high} ${x + thick},${high + r}V${from}Z` }));
    });
    if (i % every === 0) root.append(svg("text", { x: left + i * slot, y: height - 5 }, clock(p.time, false)));
    const hit = svg("rect", { class: "hit", x: left + i * slot, y: top, width: slot, height: plot, "aria-label": label(p) });
    hit.addEventListener("pointermove", e => { $("tip").textContent = label(p); $("tip").hidden = false; $("tip").style.left = `${Math.min(e.clientX + 14, innerWidth - 190)}px`; $("tip").style.top = `${e.clientY + 14}px`; });
    hit.addEventListener("pointerleave", () => { $("tip").hidden = true; });
    root.append(hit);
  });
  $("tip").hidden = true;
  $("chart").replaceChildren(root);
  $("chart-table").replaceChildren(table(["Time", "#Succeeded", "#Refused", "#Server errors"], points.filter(p => p.ok + p.refused + p.errors).reverse().map(p => [clock(p.time, false), p.ok, p.refused, p.errors]), "No requests in this time."));
}

token ? refresh() : showSignIn();
