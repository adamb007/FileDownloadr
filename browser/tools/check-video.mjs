// Checks the video Download button in a real Chromium browser (Edge, Brave, Opera), headless, with a throwaway
// profile. Local test pages each hold one video; the pointer is moved over it and the button must appear at its top
// right, just above it (or not at all), hide after the pointer leaves, and send the right link when clicked.
//
// It needs neither the app nor the browser host: the extension's native messages are recorded in its service worker
// and answered there, so it can run while FileDownloadr is open (check-browser.mjs covers the way to the app).
//
//   node browser/tools/check-video.mjs "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" browser\extension <empty work folder>
import { spawn } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import path from "node:path";

const [edge, extensionDir, work] = process.argv.slice(2).map((arg, i) => (i === 0 ? arg : path.resolve(arg)));
if (!edge || !extensionDir || !work) {
  console.error("Usage: node check-video.mjs <browser.exe> <extension folder> <empty work folder>");
  process.exit(2);
}
const EXT_ID = "inocbgmnjnfnedkeefmhhpneeijhlccl";
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (...a) => console.log(new Date().toISOString().slice(11, 23), ...a);

// --- Pages with one 640x360 video at (50, 50).
const page = (title, script) => `<!DOCTYPE html><title>${title}</title>
<style>body { margin: 0; } video { position: absolute; left: 50px; top: 50px; width: 640px; height: 360px; background: #000; }</style>
<video muted></video><script>(async () => { const v = document.querySelector("video"); ${script} })().then(() => { document.body.dataset.ready = "yes"; },
  (e) => { document.body.dataset.ready = "failed: " + e; });</script>`;
const pages = {
  "/file": page("Big Buck Bunny / Test films", `v.src = "/v/clip.mp4";`),
  "/hls": page("A stream", `await fetch("/v/master.m3u8"); v.src = URL.createObjectURL(new MediaSource());`),
  "/mse": page("Unknown source", `v.src = URL.createObjectURL(new MediaSource());`),
  "/protected": page("Protected", `
    const access = await navigator.requestMediaKeySystemAccess("org.w3.clearkey",
      [{ initDataTypes: ["webm"], videoCapabilities: [{ contentType: 'video/webm; codecs="vp8"' }] }]);
    await v.setMediaKeys(await access.createMediaKeys());
    v.src = "/v/protected.webm";`),
};
const site = http.createServer((req, res) => {
  if (pages[req.url]) {
    res.writeHead(200, { "Content-Type": "text/html" });
    res.end(pages[req.url]);
  } else if (req.url === "/v/master.m3u8") {
    res.writeHead(200, { "Content-Type": "application/vnd.apple.mpegurl" });
    res.end("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000\nlow.m3u8\n");
  } else if (req.url.startsWith("/v/")) {
    res.writeHead(200, { "Content-Type": "video/mp4" });
    res.end(Buffer.alloc(1000)); // Not a real video: the button only needs the link.
  } else { res.writeHead(404); res.end(); }
});
await new Promise((r) => site.listen(0, "127.0.0.1", r));
const origin = `http://127.0.0.1:${site.address().port}`;

const profile = path.join(work, "profile");
fs.mkdirSync(profile, { recursive: true });
const port = 9300 + Math.floor(Math.random() * 500);
const browser = spawn(edge, [
  "--headless=new", `--user-data-dir=${profile}`, `--remote-debugging-port=${port}`, `--load-extension=${extensionDir}`,
  `--disable-extensions-except=${extensionDir}`, "--no-first-run", "--no-default-browser-check", "--window-size=1024,768",
  "--autoplay-policy=no-user-gesture-required", "about:blank",
], { stdio: "ignore" });

async function json(urlPath, method = "GET") {
  for (let i = 0; i < 100; i++) {
    try { return await (await fetch(`http://127.0.0.1:${port}${urlPath}`, { method })).json(); } catch { await sleep(200); }
  }
  throw new Error("The browser's debugging port never answered");
}

function connect(wsUrl) {
  const ws = new WebSocket(wsUrl);
  let next = 0;
  const pending = new Map();
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (m.id && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
  };
  const ready = new Promise((r) => { ws.onopen = r; });
  const send = async (method, params = {}) => {
    await ready;
    const id = ++next;
    return new Promise((resolve) => { pending.set(id, resolve); ws.send(JSON.stringify({ id, method, params })); });
  };
  const evaluate = async (expression) => {
    const answer = await send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
    if (answer.error || answer.result?.exceptionDetails) throw new Error(JSON.stringify(answer.error ?? answer.result.exceptionDetails));
    return answer.result?.result?.value;
  };
  return { send, evaluate, close: () => ws.close() };
}

let ok = true;
const check = (what, condition, detail = "") => { log(condition ? "PASS" : "FAIL", what, detail); ok &&= condition; };

try {
  log("browser", (await json("/json/version")).Browser);
  let worker;
  for (let i = 0; i < 50 && !worker; i++) {
    worker = (await json("/json/list")).find((t) => t.url === `chrome-extension://${EXT_ID}/background.js`);
    if (!worker) await sleep(200);
  }
  check("the extension loaded with its development ID", !!worker);
  if (!worker) throw new Error("no extension");

  // Native messages are recorded and accepted here instead of going to the host.
  const sw = connect(worker.webSocketDebuggerUrl);
  for (let i = 0; i < 50 && (await sw.evaluate(`typeof chrome?.runtime?.sendNativeMessage`)) !== "function"; i++) await sleep(100);
  const stubbed = await sw.evaluate(`(() => {
    globalThis.sentToApp = [];
    chrome.runtime.sendNativeMessage = async (host, message) => {
      sentToApp.push(message);
      return { type: "result", id: message.id, status: "accepted" };
    };
    return "ok";
  })()`);
  check("native messages are recorded in the service worker", stubbed === "ok", String(stubbed));

  async function open(pathName) {
    const tab = await json(`/json/new?${origin}${pathName}`, "PUT");
    const p = connect(tab.webSocketDebuggerUrl);
    for (let i = 0; i < 50; i++) {
      const ready = await p.evaluate(`document.body?.dataset.ready ?? ""`);
      if (ready === "yes") break;
      if (ready.startsWith("failed")) throw new Error(`${pathName} ${ready}`);
      await sleep(100);
    }
    await sleep(300); // Let the content script read its setting.
    const moveTo = async (x, y) => {
      await p.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
      await sleep(150);
    };
    const button = () => p.evaluate(`(() => {
      const host = document.querySelector("filedownloadr-video-button");
      if (!host || host.style.display === "none") return null;
      const r = host.getBoundingClientRect();
      return { top: r.top, left: r.left, right: r.right, width: r.width, height: r.height };
    })()`);
    const labelText = async () => {
      // The button's shadow root is closed to the page, but the debugger can see into it.
      const { result } = await p.send("DOM.getDocument", { depth: -1, pierce: true });
      let text = null;
      (function walk(node, inButton) {
        inButton ||= node.nodeName === "FILEDOWNLOADR-VIDEO-BUTTON";
        if (inButton && node.nodeName === "SPAN" && node.children?.[0]?.nodeType === 3) text ??= node.children[0].nodeValue;
        for (const child of [...(node.children ?? []), ...(node.shadowRoots ?? [])]) walk(child, inButton);
      })(result.root, false);
      return text;
    };
    return { p, moveTo, button, labelText, close: async () => { p.close(); await fetch(`http://127.0.0.1:${port}/json/close/${tab.id}`); } };
  }

  // A video playing a file: the button just above its top right, and the file's link sent with the page's title.
  {
    const t = await open("/file");
    await t.moveTo(370, 230);
    const shown = await t.button();
    check("over a video playing a file, the button appears", !!shown, JSON.stringify(shown));
    check("just above the video's top right corner", shown && shown.top === 14 && shown.right === 690, JSON.stringify(shown));
    const picture = await t.p.send("Page.captureScreenshot", { format: "png", clip: { x: 0, y: 0, width: 740, height: 460, scale: 1 } });
    fs.writeFileSync(path.join(work, "button.png"), Buffer.from(picture.result.data, "base64"));
    log("a picture of it is in", path.join(work, "button.png"));

    // From the video up onto the button, then resting there: it stays.
    await t.moveTo(shown.left + 30, 60);
    await t.moveTo(shown.left + 30, shown.top + 16);
    await t.moveTo(shown.left + 32, shown.top + 15);
    await sleep(2500);
    check("it stays while the pointer is on it", !!(await t.button()));

    await t.p.send("Input.dispatchMouseEvent", { type: "mousePressed", x: shown.left + 30, y: shown.top + 16, button: "left", clickCount: 1 });
    await t.p.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: shown.left + 30, y: shown.top + 16, button: "left", clickCount: 1 });
    let sent = [];
    for (let i = 0; i < 30 && sent.length === 0; i++) { await sleep(100); sent = await sw.evaluate("sentToApp"); }
    const message = sent[0];
    check("clicking it sends the video's link to the app", message?.url === `${origin}/v/clip.mp4` && message?.source === "media", JSON.stringify(message));
    check("with its page and title", message?.pageUrl === `${origin}/file` && message?.pageTitle === "Big Buck Bunny / Test films");
    await sleep(200);
    check("and the button says it was sent", (await t.labelText()) === "Sent to FileDownloadr", await t.labelText());

    await t.moveTo(900, 600);
    await sleep(4500); // The answer stays 4 seconds, then the button hides 2 seconds after the pointer left.
    await sleep(2200);
    check("it hides once the pointer has left the video", (await t.button()) === null);
    await t.close();
  }

  // An HLS stream played through MediaSource: the playlist the page fetched is sent.
  {
    const t = await open("/hls");
    await t.moveTo(370, 230);
    check("over a stream, the button appears", !!(await t.button()));
    const before = (await sw.evaluate("sentToApp")).length;
    const b = await t.button();
    await t.p.send("Input.dispatchMouseEvent", { type: "mousePressed", x: b.left + 30, y: b.top + 16, button: "left", clickCount: 1 });
    await t.p.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: b.left + 30, y: b.top + 16, button: "left", clickCount: 1 });
    let sent = await sw.evaluate("sentToApp");
    for (let i = 0; i < 30 && sent.length === before; i++) { await sleep(100); sent = await sw.evaluate("sentToApp"); }
    check("clicking it sends the playlist", sent[before]?.url === `${origin}/v/master.m3u8`, JSON.stringify(sent[before]));
    await t.close();
  }

  // MediaSource with no playlist seen, and a protected video: no button.
  for (const [pathName, what] of [["/mse", "a video whose source isn't known"], ["/protected", "a Clear Key protected video"]]) {
    const t = await open(pathName);
    await t.moveTo(370, 230);
    await t.moveTo(380, 240);
    check(`no button over ${what}`, (await t.button()) === null);
    await t.close();
  }

  // Switched off in the popup: no button.
  await sw.evaluate(`chrome.storage.local.set({ videoButton: false })`);
  {
    const t = await open("/file");
    await t.moveTo(370, 230);
    check("switched off, no button", (await t.button()) === null);
    await t.close();
  }
  sw.close();
} catch (error) {
  check("the check ran", false, error.stack ?? error.message);
} finally {
  browser.kill();
  site.close();
  await sleep(1000);
  log(ok ? "ALL PASSED" : "SOME FAILED");
  process.exit(ok ? 0 : 1);
}
