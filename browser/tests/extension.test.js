import assert from "node:assert/strict";
import { describe, test } from "node:test";
import {
  KEYS_KEEP_MS,
  acceptLanguage,
  cookieHeader,
  downloadMessage,
  fileNameOf,
  isNeverHandled,
  isWebLink,
  recentKeys,
} from "../extension/common.js";
import { createExtension } from "../extension/extension.js";

const EXTENSION_ID = "inocbgmnjnfnedkeefmhhpneeijhlccl";

/** Stand-ins for the browser's extension API, recording what the extension did. */
function fakeBrowser({ reply = { type: "result", status: "accepted" }, cookies = [] } = {}) {
  const calls = { native: [], cancelled: [], erased: [], downloads: [], notifications: [], menus: [], cookieUrls: [] };
  const session = {};
  const listeners = {};
  const event = (name) => ({ addListener: (listener) => { listeners[name] = listener; } });
  const chrome = {
    runtime: {
      id: EXTENSION_ID,
      sendNativeMessage: async (host, message) => {
        calls.native.push({ host, message });
        if (reply instanceof Error) throw reply;
        return typeof reply === "function" ? reply(message) : reply;
      },
      onMessage: event("message"),
      onInstalled: event("installed"),
    },
    downloads: {
      onDeterminingFilename: event("filename"),
      cancel: async (id) => { calls.cancelled.push(id); },
      erase: async (query) => { calls.erased.push(query.id); return [query.id]; },
      download: async (options) => { calls.downloads.push(options.url); return 99; },
    },
    cookies: {
      getAll: async ({ url }) => { calls.cookieUrls.push(url); return cookies; },
    },
    contextMenus: {
      removeAll: async () => { calls.menus.length = 0; },
      create: (menu) => { calls.menus.push(menu); },
      onClicked: event("menu"),
    },
    storage: {
      session: {
        get: async (key) => ({ [key]: session[key] }),
        set: async (values) => { Object.assign(session, values); },
      },
    },
    notifications: {
      create: async (options) => { calls.notifications.push(options.message); return "n"; },
    },
  };
  return { chrome, calls, listeners, session };
}

function extension(browser, env = {}) {
  const clock = { now: 1_000_000 };
  const ext = createExtension(browser.chrome, {
    userAgent: "Mozilla/5.0 Test",
    languages: ["en-GB", "en"],
    now: () => clock.now,
    ...env,
  });
  return { ext, clock };
}

/** A download as the browser describes it while waiting for its name. */
function item(overrides = {}) {
  return {
    id: 7,
    url: "https://example.com/get?file=1",
    finalUrl: "https://cdn.example.com/files/setup.exe",
    referrer: "https://example.com/downloads",
    filename: "C:\\Users\\Me\\Downloads\\setup.exe",
    totalBytes: 5_000_000,
    fileSize: 0,
    state: "in_progress",
    incognito: false,
    ...overrides,
  };
}

/** Runs onDeterminingFilename and waits until the extension has suggested a name or finished with the download. */
async function determine(ext, download) {
  let suggested = false;
  let settle;
  const done = new Promise((resolve) => { settle = resolve; });
  const returned = ext.onDeterminingFilename(download, () => { suggested = true; settle(); });
  if (returned === true) await Promise.race([done, new Promise((resolve) => setTimeout(resolve, 200))]);
  return { returned, suggested };
}

describe("the browser's downloads", () => {
  test("are offered to FileDownloadr with the cookies, referrer and headers, and taken off the browser's list when accepted", async () => {
    const browser = fakeBrowser({ cookies: [{ name: "session", value: "abc" }, { name: "theme", value: "dark" }] });
    const { ext } = extension(browser);

    const { returned, suggested } = await determine(ext, item());

    assert.equal(returned, true);
    assert.equal(suggested, false);
    assert.equal(browser.calls.native.length, 1);
    assert.equal(browser.calls.native[0].host, "filedownloadr");
    assert.deepEqual(browser.calls.native[0].message, {
      type: "download",
      id: "download-7-1",
      url: "https://cdn.example.com/files/setup.exe",
      source: "download",
      keys: [],
      headers: { "User-Agent": "Mozilla/5.0 Test", "Accept-Language": "en-GB,en;q=0.9" },
      fileName: "setup.exe",
      fileSize: 5_000_000,
      referrer: "https://example.com/downloads",
      cookies: "session=abc; theme=dark",
    });
    assert.deepEqual(browser.calls.cookieUrls, ["https://cdn.example.com/files/setup.exe"]);
    assert.deepEqual(browser.calls.cancelled, [7]);
    assert.deepEqual(browser.calls.erased, [7]);
  });

  for (const [what, reply] of [
    ["declined", { type: "result", status: "declined", message: "FileDownloadr isn't set to take this type of file." }],
    ["failed", { type: "result", status: "failed" }],
    ["not answered as expected", { type: "hello" }],
    ["FileDownloadr not installed", new Error("Specified native messaging host not found.")],
  ]) {
    test(`are left to the browser when ${what}`, async () => {
      const browser = fakeBrowser({ reply });
      const { ext } = extension(browser);

      const { suggested } = await determine(ext, item());

      assert.equal(suggested, true);
      assert.deepEqual(browser.calls.cancelled, []);
      assert.deepEqual(browser.calls.erased, []);
    });
  }

  test("are left to the browser when FileDownloadr doesn't answer in time", async () => {
    const browser = fakeBrowser({ reply: () => new Promise(() => {}) });
    const { ext } = extension(browser, { replyTimeoutMs: 20 });

    const { suggested } = await determine(ext, item());

    assert.equal(suggested, true);
    assert.deepEqual(browser.calls.cancelled, []);
  });

  for (const [what, overrides] of [
    ["the extension's own (the fallback for a link)", { byExtensionId: EXTENSION_ID }],
    ["in a private window", { incognito: true }],
    ["already finished", { state: "complete" }],
    ["made in the page (blob:)", { url: "blob:https://example.com/1", finalUrl: "blob:https://example.com/1" }],
    ["data: links", { url: "data:text/plain,hi", finalUrl: "" }],
    ["from YouTube's video servers", { finalUrl: "https://rr2---sn-x.googlevideo.com/videoplayback" }],
    ["started from a YouTube page", { referrer: "https://www.youtube.com/watch?v=1" }],
  ]) {
    test(`aren't offered: ${what}`, async () => {
      const browser = fakeBrowser();
      const { ext } = extension(browser);

      const { returned } = await determine(ext, item(overrides));

      assert.equal(returned, undefined);
      assert.deepEqual(browser.calls.native, []);
    });
  }

  test("use the link the browser started with when there's no final one, and the size once known", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    await determine(ext, item({ finalUrl: "", totalBytes: 0, fileSize: 1234, filename: "" }));

    const message = browser.calls.native[0].message;
    assert.equal(message.url, "https://example.com/get?file=1");
    assert.equal(message.fileSize, 1234);
    assert.equal(message.fileName, undefined);
  });

  test("still go to FileDownloadr when the cookies can't be read, just without them", async () => {
    const browser = fakeBrowser();
    browser.chrome.cookies.getAll = async () => { throw new Error("No host permission"); };
    const { ext } = extension(browser);

    await determine(ext, item());

    assert.equal(browser.calls.native[0].message.cookies, undefined);
    assert.deepEqual(browser.calls.cancelled, [7]);
  });
});

describe("the keys held", () => {
  test("as a link was pressed go with the download it starts, for a short while", async () => {
    const browser = fakeBrowser();
    const { ext, clock } = extension(browser);

    ext.onMessage({ type: "keys", keys: ["alt", "meta", "shift"] }, { id: EXTENSION_ID });
    clock.now += 2_000;
    await determine(ext, item({ id: 1 }));
    clock.now += KEYS_KEEP_MS;
    await determine(ext, item({ id: 2 }));

    assert.deepEqual(browser.calls.native.map((call) => call.message.keys), [["alt", "shift"], []]);
  });

  test("are cleared by a press on a link without them", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    ext.onMessage({ type: "keys", keys: ["alt"] }, { id: EXTENSION_ID });
    ext.onMessage({ type: "keys", keys: [] }, { id: EXTENSION_ID });
    await determine(ext, item());

    assert.deepEqual(browser.calls.native[0].message.keys, []);
  });

  test("are kept for a restarted service worker", async () => {
    const browser = fakeBrowser();
    const first = extension(browser);
    first.ext.onMessage({ type: "keys", keys: ["ctrl"] }, { id: EXTENSION_ID });
    await new Promise((resolve) => setImmediate(resolve));

    const restarted = extension(browser);
    await determine(restarted.ext, item());

    assert.deepEqual(browser.calls.native[0].message.keys, ["ctrl"]);
  });

  test("are only taken from the extension's own content script", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    ext.onMessage({ type: "keys", keys: ["alt"] }, { id: "another-extension" });
    ext.onMessage({ type: "something", keys: ["alt"] }, { id: EXTENSION_ID });
    ext.onMessage({ type: "keys", keys: "alt" }, { id: EXTENSION_ID });
    await determine(ext, item());

    assert.deepEqual(browser.calls.native[0].message.keys, []);
  });
});

describe("Download with FileDownloadr, on a link", () => {
  const click = { menuItemId: "download-link", linkUrl: "https://files.example.com/a.pdf", pageUrl: "https://example.com/docs" };
  const tab = { url: "https://example.com/docs", title: "Docs" };

  test("is added to the page's menu for web links", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    await ext.onInstalled();
    await ext.onInstalled(); // Updated: not added twice.

    assert.deepEqual(browser.calls.menus, [{
      id: "download-link",
      title: "Download with FileDownloadr",
      contexts: ["link"],
      targetUrlPatterns: ["http://*/*", "https://*/*"],
    }]);
  });

  test("sends the link, its page and its cookies to FileDownloadr", async () => {
    const browser = fakeBrowser({ cookies: [{ name: "a", value: "1" }] });
    const { ext } = extension(browser);

    await ext.onMenuClicked(click, tab);

    assert.deepEqual(browser.calls.native[0].message, {
      type: "download",
      id: "link-1",
      url: "https://files.example.com/a.pdf",
      source: "link",
      keys: [],
      headers: { "User-Agent": "Mozilla/5.0 Test", "Accept-Language": "en-GB,en;q=0.9" },
      referrer: "https://example.com/docs",
      pageUrl: "https://example.com/docs",
      pageTitle: "Docs",
      cookies: "a=1",
    });
    assert.deepEqual(browser.calls.downloads, []);
    assert.deepEqual(browser.calls.notifications, []);
  });

  test("says why, when FileDownloadr declines it", async () => {
    const browser = fakeBrowser({ reply: { type: "result", status: "declined", message: "Not today." } });
    const { ext } = extension(browser);

    await ext.onMenuClicked(click, tab);

    assert.deepEqual(browser.calls.notifications, ["Not today."]);
    assert.deepEqual(browser.calls.downloads, []);
  });

  test("is downloaded by the browser when FileDownloadr can't be reached", async () => {
    for (const reply of [new Error("Specified native messaging host not found."), { type: "result", status: "failed" }]) {
      const browser = fakeBrowser({ reply });
      const { ext } = extension(browser);

      await ext.onMenuClicked(click, tab);

      assert.deepEqual(browser.calls.downloads, ["https://files.example.com/a.pdf"]);
    }
  });

  test("isn't sent for YouTube, saying so", async () => {
    for (const [link, page] of [["https://youtu.be/abc", "https://example.com/"], ["https://example.com/a.mp4", "https://m.youtube.com/watch"]]) {
      const browser = fakeBrowser();
      const { ext } = extension(browser);

      await ext.onMenuClicked({ menuItemId: "download-link", linkUrl: link, pageUrl: page }, { url: page });

      assert.deepEqual(browser.calls.native, []);
      assert.deepEqual(browser.calls.notifications, ["FileDownloadr doesn't download from YouTube."]);
    }
  });

  test("ignores other menu items and links that aren't web links", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    await ext.onMenuClicked({ ...click, menuItemId: "other" }, tab);
    await ext.onMenuClicked({ ...click, linkUrl: "mailto:someone@example.com" }, tab);

    assert.deepEqual(browser.calls.native, []);
  });
});

describe("the extension starts", () => {
  test("listening for downloads, menu clicks, keys and being installed", () => {
    const browser = fakeBrowser();
    extension(browser).ext.start();
    assert.deepEqual(Object.keys(browser.listeners).sort(), ["filename", "installed", "menu", "message"]);
  });
});

describe("common pieces", () => {
  test("web links are http and https only", () => {
    assert.equal(isWebLink("https://example.com/a"), true);
    assert.equal(isWebLink("http://example.com/a"), true);
    for (const link of ["blob:https://example.com/1", "data:,x", "file:///C:/a.txt", "ftp://example.com/a", "javascript:alert(1)", "", "not a link"]) {
      assert.equal(isWebLink(link), false, link);
    }
  });

  test("YouTube and its servers are recognised, look-alikes aren't", () => {
    for (const link of ["https://youtube.com/", "https://www.YouTube.com./watch", "https://youtu.be/x", "https://r1.googlevideo.com/v", "https://i.ytimg.com/a.jpg", "https://www.youtube-nocookie.com/embed/1"]) {
      assert.equal(isNeverHandled(link), true, link);
    }
    for (const link of ["https://notyoutube.com/", "https://youtube.com.example/", "https://example.com/youtube.com", undefined, "rubbish"]) {
      assert.equal(isNeverHandled(link), false, String(link));
    }
  });

  test("cookies, languages and file names are written as the app reads them", () => {
    assert.equal(cookieHeader([{ name: "a", value: "1" }, { name: "b", value: "x=y" }]), "a=1; b=x=y");
    assert.equal(cookieHeader([]), "");
    assert.equal(acceptLanguage(["en-GB", "en", "fr"]), "en-GB,en;q=0.9,fr;q=0.8");
    assert.equal(acceptLanguage([]), "");
    assert.equal(acceptLanguage(undefined), "");
    assert.equal(fileNameOf("C:\\Users\\Me\\Downloads\\report.pdf"), "report.pdf");
    assert.equal(fileNameOf("/home/me/Downloads/report.pdf"), "report.pdf");
    assert.equal(fileNameOf(""), undefined);
    assert.equal(fileNameOf(undefined), undefined);
  });

  test("keys count only for a recent click", () => {
    const last = { keys: ["alt"], time: 1000 };
    assert.deepEqual(recentKeys(last, 1000 + KEYS_KEEP_MS), ["alt"]);
    assert.deepEqual(recentKeys(last, 1001 + KEYS_KEEP_MS), []);
    assert.deepEqual(recentKeys(last, 999), []); // The clock went back.
    assert.deepEqual(recentKeys(null, 1000), []);
  });

  test("a download message leaves out what isn't known or isn't a web page", () => {
    assert.deepEqual(downloadMessage({ id: "1", url: "https://example.com/a", referrer: "about:blank", pageUrl: "chrome://newtab", size: -1, source: "download" }), {
      type: "download",
      id: "1",
      url: "https://example.com/a",
      source: "download",
      keys: [],
      headers: {},
    });
  });
});

describe("the video button", () => {
  const sender = {
    id: EXTENSION_ID,
    url: "https://player.example.net/embed/5",
    tab: { url: "https://example.com/films/5", title: "Big Buck Bunny / Example films" },
  };

  /** Sends the button's message as the content script does, and returns the answer shown on the button. */
  function press(ext, url, from = sender) {
    return new Promise((resolve) => {
      const kept = ext.onMessage({ type: "media", url }, from, resolve);
      assert.equal(kept, true);
    });
  }

  test("sends the video's address with its page, title and cookies, and says so on the button", async () => {
    const browser = fakeBrowser({ cookies: [{ name: "auth", value: "x" }] });
    const { ext } = extension(browser);

    const answer = await press(ext, "https://cdn.example.net/films/5/master.m3u8");

    assert.deepEqual(answer, { ok: true, text: "Sent to FileDownloadr" });
    assert.deepEqual(browser.calls.native[0].message, {
      type: "download",
      id: "media-1",
      url: "https://cdn.example.net/films/5/master.m3u8",
      source: "media",
      keys: [],
      headers: { "User-Agent": "Mozilla/5.0 Test", "Accept-Language": "en-GB,en;q=0.9" },
      referrer: "https://player.example.net/embed/5",
      pageUrl: "https://example.com/films/5",
      pageTitle: "Big Buck Bunny / Example films",
      cookies: "auth=x",
    });
  });

  test("shows why when FileDownloadr declines it, or can't be reached", async () => {
    const declined = fakeBrowser({ reply: { type: "result", status: "declined", message: "Not this one." } });
    assert.deepEqual(await press(extension(declined).ext, "https://cdn.example.net/a.mp4"), { ok: false, text: "Not this one." });

    const missing = fakeBrowser({ reply: new Error("Specified native messaging host not found.") });
    assert.deepEqual(await press(extension(missing).ext, "https://cdn.example.net/a.mp4"), { ok: false, text: "FileDownloadr couldn't be reached" });
    assert.deepEqual(missing.calls.downloads, []); // A video isn't handed to the browser instead.
  });

  test("never sends YouTube, or what isn't a web address", async () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    assert.deepEqual(await press(ext, "https://rr1.googlevideo.com/videoplayback"), { ok: false, text: "FileDownloadr doesn't download from YouTube" });
    assert.deepEqual(await press(ext, "https://cdn.example.net/a.mp4", { ...sender, url: "https://www.youtube.com/embed/1" }),
      { ok: false, text: "FileDownloadr doesn't download from YouTube" });
    assert.deepEqual(await press(ext, "blob:https://example.com/1"), { ok: false, text: "This video can't be downloaded" });
    assert.deepEqual(browser.calls.native, []);
  });

  test("only listens to its own content script", () => {
    const browser = fakeBrowser();
    const { ext } = extension(browser);

    assert.equal(ext.onMessage({ type: "media", url: "https://example.com/a.mp4" }, { ...sender, id: "another" }, () => {}), undefined);
    assert.equal(ext.onMessage({ type: "media", url: 5 }, sender, () => {}), undefined);
    assert.deepEqual(browser.calls.native, []);
  });
});
