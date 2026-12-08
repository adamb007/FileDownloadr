// The extension's service worker. Everything is in extension.js, which tests run with stand-ins for the browser.
import { createExtension } from "./extension.js";

createExtension(chrome, {
  userAgent: navigator.userAgent,
  languages: navigator.languages,
  now: () => Date.now(),
}).start();
