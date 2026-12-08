// Shows whether FileDownloadr is installed: the browser host answers hello itself, without starting the app.
import { HOST } from "./common.js";

const status = document.getElementById("status");
try {
  const reply = await chrome.runtime.sendNativeMessage(HOST, { type: "hello", id: "popup" });
  status.textContent = reply?.type === "hello"
    ? `FileDownloadr ${reply.version} is installed. Downloads go to it.`
    : "FileDownloadr didn't answer as expected. Downloads are left to the browser.";
} catch {
  status.textContent = "FileDownloadr isn't installed, or couldn't be reached. Downloads are left to the browser.";
}

// The video button, on unless switched off here (content.js follows the change at once).
const videoButton = document.getElementById("videoButton");
videoButton.checked = (await chrome.storage.local.get("videoButton")).videoButton !== false;
videoButton.addEventListener("change", () => chrome.storage.local.set({ videoButton: videoButton.checked }));
