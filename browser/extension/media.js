// What the video button decides without the page's help, so Node can test it. A content script (no modules), so it
// leaves its functions on globalThis.FileDownloadrMedia for content.js.
(() => {
  /** Sites the button never shows on (the same list as NEVER_HANDLED in common.js and BrowserRules.NeverHandled). */
  const NEVER_HANDLED = ["youtube.com", "youtu.be", "youtube-nocookie.com", "youtubekids.com", "googlevideo.com", "ytimg.com"];

  /** Smaller videos (such as previews and adverts in a list) get no button. */
  const MIN_WIDTH = 200;
  const MIN_HEIGHT = 112;

  /** Space between the button and the top of the video it hangs above. */
  const GAP = 4;

  /** Space between the button and the video's top right corner, when it has to go inside it. */
  const INSET = 10;

  /** Stream playlists found a little before the video started loading still count (players often fetch them first). */
  const EARLY_MS = 10_000;

  function isNeverHandledHost(hostname) {
    const host = (hostname ?? "").toLowerCase().replace(/\.$/, "");
    return NEVER_HANDLED.some((site) => host === site || host.endsWith("." + site));
  }

  function webLink(text) {
    try {
      const url = new URL(text);
      return url.protocol === "http:" || url.protocol === "https:" ? url : null;
    } catch {
      return null;
    }
  }

  /** An HLS or DASH playlist, by its address (.m3u8 or .mpd). */
  function isStreamLink(text) {
    const url = webLink(text);
    return url !== null && /\.(m3u8|mpd)$/i.test(url.pathname);
  }

  /**
   * What the button downloads for a video, or null if there's nothing it can: the video's own address when it plays
   * a file, otherwise (a stream played from memory, a blob: address) the first playlist the page loaded for it.
   * Never a protected video's: the app refuses those anyway (CLAUDE.md, rule 1).
   *
   * @param video Its currentSrc, src, whether it's protected (given keys, or sent an "encrypted" event) and when
   *   it started loading (performance time, or undefined).
   * @param streams Playlists the page loaded: { name, startTime }.
   */
  function mediaLinkFor(video, streams) {
    if (video.isProtected) return null;
    const source = video.currentSrc || video.src || "";
    if (webLink(source)) return source;
    if (source && !source.startsWith("blob:")) return null; // data: and the like.

    const since = video.loadStart === undefined ? -Infinity : video.loadStart - EARLY_MS;
    const found = streams
      .filter((entry) => entry.startTime >= since && isStreamLink(entry.name))
      .sort((a, b) => a.startTime - b.startTime)[0];
    return found ? found.name : null;
  }

  /** Big enough, and on screen, for a button. */
  function isBigEnough(rect, viewport) {
    return rect.width >= MIN_WIDTH && rect.height >= MIN_HEIGHT
      && rect.bottom > 0 && rect.right > 0 && rect.top < viewport.height && rect.left < viewport.width;
  }

  /**
   * Where the button goes (fixed, in the viewport): just above the video's top right corner, as Internet Download
   * Manager's does. When there's no room above it (the video is at the top of the window, full screen, or its top has
   * scrolled away), inside the corner instead, kept on screen but never below the video.
   */
  function buttonPlace(rect, button, viewport) {
    const right = Math.min(rect.right, viewport.width);
    const above = rect.top - GAP - button.height;
    if (above >= 0) {
      return { top: Math.round(above), left: Math.round(Math.max(rect.left, right - button.width)) };
    }
    const top = Math.min(Math.max(rect.top, 0) + INSET, rect.bottom - button.height - INSET);
    return { top: Math.round(top), left: Math.round(Math.max(rect.left + INSET, right - button.width - INSET)) };
  }

  /** The point is over the rectangle. */
  function contains(rect, x, y) {
    return x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom;
  }

  globalThis.FileDownloadrMedia = {
    NEVER_HANDLED, isNeverHandledHost, isStreamLink, mediaLinkFor, isBigEnough, buttonPlace, contains,
  };
})();
