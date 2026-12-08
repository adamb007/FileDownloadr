// Checks the extension in a real Chromium browser (Edge, Brave, Opera; Chrome no longer loads extensions from the
// command line), headless, with a throwaway profile: the extension loads with its development ID, the browser starts
// the browser host, and downloads clicked on a local test page reach the app with their cookie, name, size, referrer
// and keys; accepted ones aren't saved by the browser, declined ones are.
//
// This script stands in for the app on its pipe, so close FileDownloadr first. The browser host must be registered
// (run FileDownloadr once: it registers itself; Edge, Brave and Opera all find it through Chrome's key).
//
//   node browser/tools/check-browser.mjs "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" browser\extension <empty work folder>
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import net from "node:net";
import path from "node:path";

const [edge, extensionDir, work] = process.argv.slice(2).map((arg, i) => (i === 0 ? arg : path.resolve(arg)));
if (!edge || !extensionDir || !work) {
  console.error("Usage: node check-browser.mjs <browser.exe> <extension folder> <empty work folder>");
  process.exit(2);
}
const EXT_ID = "inocbgmnjnfnedkeefmhhpneeijhlccl";
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (...a) => console.log(new Date().toISOString().slice(11, 23), ...a);

// --- Stand-in app on the per-user pipe (LocalPipes.NameFor("Browser")).
const domain = process.env.USERDOMAIN, user = process.env.USERNAME;
const tag = createHash("sha256").update(`${domain}\\${user}`, "utf8").digest("hex").toUpperCase().slice(0, 16);
const pipe = `\\\\.\\pipe\\FileDownloadr.Browser.${tag}`;
const received = [];
let answer = "accepted";
const app = net.createServer((socket) => {
  let buffer = Buffer.alloc(0);
  socket.on("data", (chunk) => {
    buffer = Buffer.concat([buffer, chunk]);
    while (buffer.length >= 4) {
      const length = buffer.readUInt32LE(0);
      if (buffer.length < 4 + length) break;
      const message = JSON.parse(buffer.subarray(4, 4 + length).toString("utf8"));
      buffer = buffer.subarray(4 + length);
      received.push(message);
      log("app got", JSON.stringify(message));
      const reply = Buffer.from(JSON.stringify({ type: "result", id: message.id, status: answer, message: answer === "declined" ? "Left to the browser (test)." : undefined }));
      const frame = Buffer.alloc(4); frame.writeUInt32LE(reply.length);
      socket.write(Buffer.concat([frame, reply]));
    }
  });
  socket.on("error", () => {});
});
await new Promise((resolve, reject) => app.listen(pipe, resolve).on("error", reject));
log("stand-in app on", pipe);

// --- A site with a cookie and a file.
const site = http.createServer((req, res) => {
  if (req.url === "/") {
    res.writeHead(200, { "Content-Type": "text/html", "Set-Cookie": "session=abc123; Path=/; HttpOnly" });
    res.end(`<!DOCTYPE html><title>Test downloads</title><a id="file" href="/files/setup.exe" style="display:block;font-size:40px">setup.exe</a><a id="other" href="/files/tool.zip" style="display:block;font-size:40px">tool.zip</a>`);
  } else if (req.url.startsWith("/files/")) {
    const name = req.url.slice(7);
    log("site served", req.url, "cookie:", req.headers.cookie ?? "(none)");
    const body = Buffer.alloc(300_000, 7);
    res.writeHead(200, { "Content-Type": "application/octet-stream", "Content-Length": body.length, "Content-Disposition": `attachment; filename="${name}"` });
    res.end(body);
  } else { res.writeHead(404); res.end(); }
});
await new Promise((r) => site.listen(0, "127.0.0.1", r));
const origin = `http://127.0.0.1:${site.address().port}`;

// --- Edge with the extension, saving into the work folder.
const profile = path.join(work, "profile"), downloads = path.join(work, "downloads");
fs.mkdirSync(path.join(profile, "Default"), { recursive: true });
fs.mkdirSync(downloads, { recursive: true });
fs.writeFileSync(path.join(profile, "Default", "Preferences"), JSON.stringify({
  download: { default_directory: downloads, prompt_for_download: false, directory_upgrade: true },
}));
const port = 9300 + Math.floor(Math.random() * 500);
const browser = spawn(edge, [
  "--headless=new", `--user-data-dir=${profile}`, `--remote-debugging-port=${port}`, `--load-extension=${extensionDir}`,
  `--disable-extensions-except=${extensionDir}`, "--no-first-run", "--no-default-browser-check", "--disable-features=msEdgeSidebarV2", "about:blank",
], { stdio: "ignore" });

async function json(urlPath, method = "GET") {
  for (let i = 0; i < 100; i++) {
    try { return await (await fetch(`http://127.0.0.1:${port}${urlPath}`, { method })).json(); } catch { await sleep(200); }
  }
  throw new Error("Edge's debugging port never answered");
}

function connect(wsUrl) {
  const ws = new WebSocket(wsUrl);
  let next = 0;
  const pending = new Map();
  const events = [];
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (m.id && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); } else events.push(m);
  };
  const ready = new Promise((r) => { ws.onopen = r; });
  const send = async (method, params = {}) => {
    await ready;
    const id = ++next;
    return new Promise((resolve) => { pending.set(id, resolve); ws.send(JSON.stringify({ id, method, params })); });
  };
  return { send, events, close: () => ws.close() };
}

let ok = true;
const check = (what, condition, detail = "") => { log(condition ? "PASS" : "FAIL", what, detail); ok &&= condition; };

try {
  const version = await json("/json/version");
  log("browser", version.Browser);

  // The extension's service worker.
  let worker;
  for (let i = 0; i < 50 && !worker; i++) {
    worker = (await json("/json/list")).find((t) => t.url === `chrome-extension://${EXT_ID}/background.js`);
    if (!worker) await sleep(200);
  }
  check("the extension loaded with its development ID", !!worker);
  if (!worker) throw new Error("no extension");

  // The browser starts the host, which answers hello itself.
  const sw = connect(worker.webSocketDebuggerUrl);
  const hello = await sw.send("Runtime.evaluate", {
    expression: `chrome.runtime.sendNativeMessage("filedownloadr", { type: "hello", id: "check" })`, awaitPromise: true, returnByValue: true,
  });
  const helloValue = hello.result?.result?.value;
  check("the browser started the host and it answered hello", helloValue?.type === "hello" && helloValue?.protocol === 1, JSON.stringify(helloValue ?? hello.result));
  const menu = await sw.send("Runtime.evaluate", { expression: `new Promise(r => chrome.contextMenus.update("download-link", {}, () => r(chrome.runtime.lastError?.message ?? "exists")))`, awaitPromise: true, returnByValue: true });
  check("the link menu item was added", menu.result?.result?.value === "exists", JSON.stringify(menu.result?.result?.value));

  // A page with a cookie; click the file link.
  const tab = await json(`/json/new?${origin}/`, "PUT");
  const page = connect(tab.webSocketDebuggerUrl);
  await page.send("Page.enable");
  await sleep(1500);
  const box = async (id) => (await page.send("Runtime.evaluate", { expression: `JSON.stringify(document.getElementById("${id}").getBoundingClientRect())`, returnByValue: true })).result.result.value;
  async function click(id, modifiers = 0) {
    const r = JSON.parse(await box(id));
    const x = r.x + 20, y = r.y + r.height / 2;
    await page.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, modifiers });
    await page.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 1, modifiers });
    await page.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 1, modifiers });
  }

  await click("file");
  for (let i = 0; i < 50 && received.length < 1; i++) await sleep(200);
  const first = received[0];
  check("a clicked download reached the app", !!first, JSON.stringify(first ?? {}));
  check("with the site's HttpOnly cookie", first?.cookies === "session=abc123");
  check("with its name, size and referrer", first?.fileName === "setup.exe" && first?.fileSize === 300000 && first?.referrer === `${origin}/`);
  check("with the browser's user agent", (first?.headers?.["User-Agent"] ?? "").startsWith("Mozilla/5.0"), first?.headers?.["User-Agent"]);
  await sleep(2500);
  check("and accepted, the browser saved nothing", fs.readdirSync(downloads).length === 0, fs.readdirSync(downloads).join(", "));

  // Declined: the browser carries on and saves it itself.
  answer = "declined";
  await click("other");
  for (let i = 0; i < 50 && received.length < 2; i++) await sleep(200);
  check("a second download reached the app", received[1]?.fileName === "tool.zip");
  for (let i = 0; i < 50 && !fs.readdirSync(downloads).includes("tool.zip"); i++) await sleep(200);
  check("declined, the browser saved it itself", fs.readdirSync(downloads).includes("tool.zip"), fs.readdirSync(downloads).join(", "));

  // Alt held: the content script reports it, and it goes with the download.
  answer = "declined";
  await click("file", 1);
  for (let i = 0; i < 50 && received.length < 3; i++) await sleep(200);
  check("Alt held as the link was clicked went with the download", JSON.stringify(received[2]?.keys) === '["alt"]', JSON.stringify(received[2]?.keys));

  page.close();
  sw.close();
} catch (error) {
  check("the check ran", false, error.message);
} finally {
  browser.kill();
  app.close();
  site.close();
  await sleep(1000);
  log(ok ? "ALL PASSED" : "SOME FAILED");
  process.exit(ok ? 0 : 1);
}
