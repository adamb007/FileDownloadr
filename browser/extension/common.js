// What the extension works out without the browser's help, kept apart so it can be tested in Node.

/** The native messaging host FileDownloadr installs (NativeHostManifest.HostName in the app). */
export const HOST = "filedownloadr";

/**
 * Sites never handed to FileDownloadr, whatever its settings (BrowserRules.NeverHandled in the app, which refuses them
 * too): the stores' rules, and YouTube's scrambled video links are too close to getting round a protection measure.
 */
export const NEVER_HANDLED = ["youtube.com", "youtu.be", "youtube-nocookie.com", "youtubekids.com", "googlevideo.com", "ytimg.com"];

/** How long after a click the keys held for it still count for a download it starts. */
export const KEYS_KEEP_MS = 10_000;

/** How long FileDownloadr has to answer before the browser goes ahead with a download itself. */
export const REPLY_TIMEOUT_MS = 60_000;

/** An http or https address (not blob:, data:, file: and the like, which the app can't fetch). */
export function isWebLink(text) {
  try {
    const url = new URL(text);
    return url.protocol === "http:" || url.protocol === "https:";
  } catch {
    return false;
  }
}

/** The address is on YouTube (or its video and image servers). */
export function isNeverHandled(text) {
  let host;
  try {
    host = new URL(text).hostname.toLowerCase().replace(/\.$/, "");
  } catch {
    return false;
  }
  return NEVER_HANDLED.some((site) => host === site || host.endsWith("." + site));
}

/** The Cookie header for the cookies the browser would send. */
export function cookieHeader(cookies) {
  return cookies.map((cookie) => `${cookie.name}=${cookie.value}`).join("; ");
}

/** An Accept-Language header from the browser's languages, as browsers send it. */
export function acceptLanguage(languages) {
  return (languages ?? [])
    .slice(0, 10)
    .map((language, i) => (i === 0 ? language : `${language};q=${Math.max(0.1, 1 - i / 10).toFixed(1)}`))
    .join(",");
}

/** The keys held for the last click, if it was recent enough to have started this download. */
export function recentKeys(last, now) {
  return last && now - last.time >= 0 && now - last.time <= KEYS_KEEP_MS ? last.keys : [];
}

/** The file's name from the full path the browser chose (on Windows with backslashes). */
export function fileNameOf(path) {
  const name = (path ?? "").split(/[\\/]/).pop();
  return name || undefined;
}

/**
 * A download message for the app (BrowserDownload in the app, which checks it again): the link, where it came from,
 * the cookies and the headers the browser would send.
 */
export function downloadMessage({ id, url, fileName, size, referrer, pageUrl, pageTitle, cookies, userAgent, languages, keys, source }) {
  const headers = {};
  if (userAgent) headers["User-Agent"] = userAgent;
  const language = acceptLanguage(languages);
  if (language) headers["Accept-Language"] = language;

  const message = { type: "download", id, url, source, keys: keys ?? [], headers };
  if (fileName) message.fileName = fileName;
  if (size > 0) message.fileSize = size;
  if (referrer && isWebLink(referrer)) message.referrer = referrer;
  if (pageUrl && isWebLink(pageUrl)) message.pageUrl = pageUrl;
  if (pageTitle) message.pageTitle = pageTitle;
  if (cookies !== undefined) message.cookies = cookies;
  return message;
}
