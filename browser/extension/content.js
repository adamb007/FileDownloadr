// Runs in every page (after media.js). Two jobs:
// - tells the extension which keys (Alt, Ctrl, Shift) were held as a link was pressed, so FileDownloadr's bypass key
//   can leave that download to the browser (nothing about the page or the link is sent);
// - shows a Download button over the top right of a video the pointer is over, as Internet Download Manager does,
//   unless the video is protected, on YouTube, or switched off in the extension's popup.
(() => {
  const media = globalThis.FileDownloadrMedia;

  // --- Keys held for a link.
  const isLink = (event) => event.composedPath().some((node) =>
    node instanceof HTMLAnchorElement || node instanceof HTMLAreaElement || node instanceof SVGAElement);

  const reportKeys = (event) => {
    const keys = [];
    if (event.altKey) keys.push("alt");
    if (event.ctrlKey) keys.push("ctrl");
    if (event.shiftKey) keys.push("shift");
    if (keys.length === 0 && !isLink(event)) return; // Only a plain press on a link matters (it clears earlier keys).
    send({ type: "keys", keys });
  };

  function send(message) {
    try {
      return chrome.runtime.sendMessage(message).catch(() => null);
    } catch {
      return Promise.resolve(null); // The extension was updated or removed since the page loaded.
    }
  }

  addEventListener("mousedown", reportKeys, true);
  addEventListener("keydown", (event) => {
    if (event.key === "Enter") reportKeys(event);
  }, true);

  // --- The video button.
  if (media.isNeverHandledHost(location.hostname)) return;

  let enabled = true;
  try {
    chrome.storage.local.get("videoButton").then((saved) => { enabled = saved.videoButton !== false; }, () => {});
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area === "local" && changes.videoButton) {
        enabled = changes.videoButton.newValue !== false;
        if (!enabled) hide();
      }
    });
  } catch {
    // Storage unavailable: the button stays on.
  }

  // Playlists the page loads, kept as they come (the browser's own list is cut at 250 entries).
  const streams = [];
  try {
    new PerformanceObserver((list) => {
      for (const entry of list.getEntries()) {
        if (media.isStreamLink(entry.name)) streams.push({ name: entry.name, startTime: entry.startTime });
      }
    }).observe({ type: "resource", buffered: true });
  } catch {
    // No resource timing: only videos playing a file get the button.
  }

  // Videos given decryption keys or asking for them are protected; when each started loading.
  const protectedVideos = new WeakSet();
  const loadStarts = new WeakMap();
  addEventListener("encrypted", (event) => {
    if (event.target instanceof HTMLMediaElement) protectedVideos.add(event.target);
  }, true);
  addEventListener("loadstart", (event) => {
    if (event.target instanceof HTMLMediaElement) loadStarts.set(event.target, performance.now());
  }, true);

  function linkFor(video) {
    return media.mediaLinkFor({
      currentSrc: video.currentSrc,
      src: video.src,
      isProtected: protectedVideos.has(video) || video.mediaKeys != null,
      loadStart: loadStarts.get(video),
    }, streams);
  }

  const BUTTON_SIZE = { width: 112, height: 32 };
  let host = null;
  let button = null;
  let label = null;
  let shownFor = null;
  let link = null;
  let hideTimer = 0;
  let resetTimer = 0;
  let busy = false;

  function createButton() {
    host = document.createElement("filedownloadr-video-button");
    host.style.cssText = "all: initial; position: fixed; z-index: 2147483647; display: none; top: 0; left: 0;";
    const shadow = host.attachShadow({ mode: "closed" });
    shadow.innerHTML = `
      <style>
        button {
          all: initial; box-sizing: border-box; display: flex; align-items: center; gap: 6px; cursor: pointer;
          height: ${BUTTON_SIZE.height}px; min-width: ${BUTTON_SIZE.width}px; max-width: 320px; padding: 0 12px;
          border-radius: 16px; background: rgba(0, 95, 184, 0.92); color: #fff; font: 600 13px/1 system-ui, sans-serif;
          box-shadow: 0 2px 8px rgba(0, 0, 0, 0.35); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
        }
        button:hover { background: rgba(0, 84, 166, 0.98); }
        button:focus-visible { outline: 2px solid #fff; outline-offset: 2px; }
        button[data-state="busy"] { cursor: progress; opacity: 0.85; }
        button[data-state="failed"] { background: rgba(160, 40, 40, 0.95); }
        svg { flex: none; width: 14px; height: 14px; }
        span { overflow: hidden; text-overflow: ellipsis; }
      </style>
      <button type="button" title="Download this video with FileDownloadr">
        <svg viewBox="0 0 16 16" aria-hidden="true"><path fill="currentColor" d="M7 1h2v8.2l2.6-2.6 1.4 1.4L8 13 3 8l1.4-1.4L7 9.2zM2 14h12v2H2z"/></svg>
        <span>Download</span>
      </button>`;
    button = shadow.querySelector("button");
    label = shadow.querySelector("span");
    for (const type of ["pointerdown", "mousedown", "mouseup", "dblclick"]) {
      button.addEventListener(type, (event) => event.stopPropagation());
    }
    button.addEventListener("click", onClick);
    host.addEventListener("mouseenter", () => cancelHide());
    host.addEventListener("mouseleave", () => hideSoon());
    placeHost();
  }

  /** In the page, or inside what's full screen (anything outside it can't be seen then). */
  function placeHost() {
    const full = document.fullscreenElement;
    const parent = full && !(full instanceof HTMLMediaElement) ? full : document.documentElement;
    if (host.parentNode !== parent) parent.appendChild(host);
  }

  function setLabel(text, state = "") {
    label.textContent = text;
    button.dataset.state = state;
  }

  function show(video, videoLink) {
    if (!host) createButton();
    placeHost();
    cancelHide();
    if (shownFor !== video || link !== videoLink) {
      shownFor = video;
      link = videoLink;
      if (!busy) setLabel("Download");
    }
    position();
    host.style.display = "block";
  }

  function position() {
    if (!host || !shownFor) return;
    const rect = shownFor.getBoundingClientRect();
    const viewport = { width: innerWidth, height: innerHeight };
    if (!shownFor.isConnected || !media.isBigEnough(rect, viewport)) {
      hide();
      return;
    }
    const place = media.buttonPlace(rect, { width: button.offsetWidth || BUTTON_SIZE.width, height: BUTTON_SIZE.height }, viewport);
    host.style.top = `${place.top}px`;
    host.style.left = `${place.left}px`;
  }

  function hide() {
    cancelHide();
    if (host && !busy) host.style.display = "none";
    if (!busy) shownFor = null;
  }

  /** Hides the button two seconds after the pointer left the video (not restarted by every movement). */
  function hideSoon() {
    if (hideTimer) return;
    hideTimer = setTimeout(() => {
      hideTimer = 0;
      hide();
    }, 2000);
  }

  function cancelHide() {
    clearTimeout(hideTimer);
    hideTimer = 0;
  }

  /** The largest suitable video under the pointer, with what it can download. */
  function videoAt(x, y) {
    const viewport = { width: innerWidth, height: innerHeight };
    let best = null;
    for (const video of document.getElementsByTagName("video")) {
      const rect = video.getBoundingClientRect();
      if (!media.contains(rect, x, y) || !media.isBigEnough(rect, viewport)) continue;
      const videoLink = linkFor(video);
      if (videoLink && (!best || rect.width * rect.height > best.area)) best = { video, link: videoLink, area: rect.width * rect.height };
    }
    return best;
  }

  let pointer = null;
  let frame = 0;
  addEventListener("mousemove", (event) => {
    pointer = { x: event.clientX, y: event.clientY, onButton: !!host && event.composedPath().includes(host) };
    if (!frame) frame = requestAnimationFrame(onPointer);
  }, { capture: true, passive: true });

  function onPointer() {
    frame = 0;
    if (!enabled || !pointer) return;
    if (pointer.onButton) {
      cancelHide(); // It hangs above the video, so the pointer is off the video while on it.
      return;
    }
    const found = videoAt(pointer.x, pointer.y);
    if (found) show(found.video, found.link);
    else if (shownFor && host?.style.display !== "none") hideSoon();
  }

  addEventListener("scroll", () => position(), { capture: true, passive: true });
  addEventListener("resize", () => position(), { passive: true });
  document.addEventListener("fullscreenchange", () => {
    if (!host) return;
    if (document.fullscreenElement instanceof HTMLMediaElement) hide();
    else {
      placeHost();
      position();
    }
  });

  async function onClick(event) {
    event.preventDefault();
    event.stopPropagation();
    if (busy || !link) return;
    busy = true;
    clearTimeout(resetTimer);
    setLabel("Sending…", "busy");
    const reply = await send({ type: "media", url: link });
    busy = false;
    setLabel(reply?.text ?? "FileDownloadr couldn't be reached", reply?.ok ? "" : "failed");
    position();
    resetTimer = setTimeout(() => {
      setLabel("Download");
      hideSoon();
    }, 4000);
  }
})();
