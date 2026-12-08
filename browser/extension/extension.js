import {
  HOST,
  REPLY_TIMEOUT_MS,
  cookieHeader,
  downloadMessage,
  fileNameOf,
  isNeverHandled,
  isWebLink,
  recentKeys,
} from "./common.js";

const MENU_ID = "download-link";
const KNOWN_KEYS = ["alt", "ctrl", "shift"];

/**
 * The extension's work in the browser, as Internet Download Manager's does: the browser's downloads are offered to
 * FileDownloadr before they're saved (its settings decide which it takes; the rest carry on in the browser), links can
 * be sent to it from the page's menu, and videos from the button content.js shows over them. Whenever FileDownloadr
 * can't be reached, the browser downloads a file itself, so nothing is lost.
 *
 * @param chrome The extension API (stand-ins in tests).
 * @param env The browser's user agent and languages, the clock (now) and, in tests, a shorter replyTimeoutMs.
 */
export function createExtension(chrome, env) {
  const replyTimeoutMs = env.replyTimeoutMs ?? REPLY_TIMEOUT_MS;
  let lastKeys = null;
  let sent = 0;

  /** Sends a message to the app through the browser host; null if it can't be reached or doesn't answer in time. */
  async function send(message) {
    let timer;
    const late = new Promise((resolve) => {
      timer = setTimeout(() => resolve(null), replyTimeoutMs);
    });
    try {
      return await Promise.race([chrome.runtime.sendNativeMessage(HOST, message).catch(() => null), late]);
    } finally {
      clearTimeout(timer);
    }
  }

  async function cookiesFor(url) {
    try {
      return cookieHeader(await chrome.cookies.getAll({ url }));
    } catch {
      return undefined;
    }
  }

  /** The keys held for the last click on a link; kept in session storage too, as the service worker may have been restarted since. */
  async function keysForDownload() {
    let last = lastKeys;
    if (!last) {
      try {
        last = (await chrome.storage.session.get("lastKeys")).lastKeys ?? null;
      } catch {
        last = null;
      }
    }
    return recentKeys(last, env.now());
  }

  function messageBase() {
    return { userAgent: env.userAgent, languages: env.languages };
  }

  function notify(message) {
    try {
      Promise.resolve(chrome.notifications.create({ type: "basic", iconUrl: "icons/icon-128.png", title: "FileDownloadr", message }))
        .catch(() => {});
    } catch {
      // Notifications switched off: nothing to show it with.
    }
  }

  /**
   * A download the browser is about to save. Offered to FileDownloadr while the browser waits for its name: if it's
   * taken, the browser's download is cancelled and taken off its list; otherwise the browser carries on.
   */
  function onDeterminingFilename(item, suggest) {
    const url = item.finalUrl || item.url;
    if (item.byExtensionId === chrome.runtime.id || item.incognito || item.state !== "in_progress"
      || !isWebLink(url) || isNeverHandled(url) || isNeverHandled(item.referrer)) {
      return undefined; // Left to the browser without asking.
    }

    offerDownload(item, url).then((taken) => {
      if (!taken) suggest();
    }, () => suggest());
    return true; // The name comes later (or never, if FileDownloadr takes it).
  }

  async function offerDownload(item, url) {
    const reply = await send(downloadMessage({
      ...messageBase(),
      id: `download-${item.id}-${++sent}`,
      url,
      fileName: fileNameOf(item.filename),
      size: item.totalBytes > 0 ? item.totalBytes : item.fileSize,
      referrer: item.referrer,
      cookies: await cookiesFor(url),
      keys: await keysForDownload(),
      source: "download",
    }));
    if (reply?.status !== "accepted") return false;

    try {
      await chrome.downloads.cancel(item.id);
      await chrome.downloads.erase({ id: item.id });
    } catch {
      // Already gone.
    }
    return true;
  }

  /** "Download with FileDownloadr" on a link: always offered, whatever the rules for the browser's own downloads. */
  async function onMenuClicked(info, tab) {
    if (info.menuItemId !== MENU_ID || !isWebLink(info.linkUrl)) return;
    const page = info.frameUrl || info.pageUrl || tab?.url;
    if (isNeverHandled(info.linkUrl) || isNeverHandled(page)) {
      notify("FileDownloadr doesn't download from YouTube.");
      return;
    }

    const reply = await send(downloadMessage({
      ...messageBase(),
      id: `link-${++sent}`,
      url: info.linkUrl,
      referrer: page,
      pageUrl: tab?.url ?? info.pageUrl,
      pageTitle: tab?.title,
      cookies: await cookiesFor(info.linkUrl),
      keys: [],
      source: "link",
    }));
    if (reply?.status === "accepted") return;
    if (reply?.status === "declined") {
      notify(reply.message ?? "FileDownloadr didn't take this link.");
      return;
    }

    // FileDownloadr couldn't be reached: the browser downloads it instead (and doesn't offer it again).
    try {
      await chrome.downloads.download({ url: info.linkUrl });
    } catch {
      notify("FileDownloadr couldn't be reached, and the browser couldn't download the link either.");
    }
  }

  /**
   * The video button was clicked: the video's address (a file, or a stream's playlist) goes to FileDownloadr like a
   * link the user sent, named after the tab's title. The answer is shown on the button.
   */
  async function onVideoButton(url, sender) {
    const page = sender.url || sender.tab?.url;
    if (!isWebLink(url)) return { ok: false, text: "This video can't be downloaded" };
    if (isNeverHandled(url) || isNeverHandled(page) || isNeverHandled(sender.tab?.url)) {
      return { ok: false, text: "FileDownloadr doesn't download from YouTube" };
    }

    const reply = await send(downloadMessage({
      ...messageBase(),
      id: `media-${++sent}`,
      url,
      referrer: page,
      pageUrl: sender.tab?.url ?? page,
      pageTitle: sender.tab?.title,
      cookies: await cookiesFor(url),
      keys: [],
      source: "media",
    }));
    if (reply?.status === "accepted") return { ok: true, text: "Sent to FileDownloadr" };
    if (reply?.status === "declined") return { ok: false, text: reply.message ?? "FileDownloadr didn't take it" };
    return { ok: false, text: "FileDownloadr couldn't be reached" };
  }

  /** From the content script: the keys held as a link was pressed, or the video button clicked. */
  function onMessage(message, sender, sendResponse) {
    if (sender?.id !== chrome.runtime.id) return undefined;
    if (message?.type === "media" && typeof message.url === "string") {
      onVideoButton(message.url, sender).then(sendResponse, () => sendResponse({ ok: false, text: "Something went wrong" }));
      return true; // Answered later.
    }

    if (message?.type !== "keys" || !Array.isArray(message.keys)) return undefined;
    lastKeys = { keys: message.keys.filter((key) => KNOWN_KEYS.includes(key)), time: env.now() };
    try {
      Promise.resolve(chrome.storage.session.set({ lastKeys })).catch(() => {});
    } catch {
      // Kept in memory only.
    }
    return undefined;
  }

  async function onInstalled() {
    await chrome.contextMenus.removeAll();
    chrome.contextMenus.create({
      id: MENU_ID,
      title: "Download with FileDownloadr",
      contexts: ["link"],
      targetUrlPatterns: ["http://*/*", "https://*/*"],
    });
  }

  /** Listens for everything; called at once when the service worker starts, so no event is missed. */
  function start() {
    chrome.downloads.onDeterminingFilename.addListener(onDeterminingFilename);
    chrome.contextMenus.onClicked.addListener(onMenuClicked);
    chrome.runtime.onMessage.addListener(onMessage);
    chrome.runtime.onInstalled.addListener(onInstalled);
  }

  return { start, onDeterminingFilename, onMenuClicked, onMessage, onInstalled };
}
