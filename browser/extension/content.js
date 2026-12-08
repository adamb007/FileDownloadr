// Tells the extension which keys (Alt, Ctrl, Shift) were held as a link was pressed, so FileDownloadr's bypass key can
// leave that download to the browser. Only that is sent: nothing about the page or the link.
(() => {
  const isLink = (event) => event.composedPath().some((node) =>
    node instanceof HTMLAnchorElement || node instanceof HTMLAreaElement || node instanceof SVGAElement);

  const report = (event) => {
    const keys = [];
    if (event.altKey) keys.push("alt");
    if (event.ctrlKey) keys.push("ctrl");
    if (event.shiftKey) keys.push("shift");
    if (keys.length === 0 && !isLink(event)) return; // Only a plain press on a link matters (it clears earlier keys).
    try {
      chrome.runtime.sendMessage({ type: "keys", keys }).catch(() => {});
    } catch {
      // The extension was updated or removed since the page loaded.
    }
  };

  addEventListener("mousedown", report, true);
  addEventListener("keydown", (event) => {
    if (event.key === "Enter") report(event);
  }, true);
})();
