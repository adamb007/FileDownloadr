import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { NEVER_HANDLED } from "../extension/common.js";
import "../extension/media.js";

const media = globalThis.FileDownloadrMedia;
const viewport = { width: 1280, height: 720 };
const rect = (left, top, width, height) => ({ left, top, width, height, right: left + width, bottom: top + height });

describe("the video button's link", () => {
  const streams = [
    { name: "https://cdn.example.com/show/master.m3u8?token=1", startTime: 1200 },
    { name: "https://cdn.example.com/show/720p/index.m3u8", startTime: 1500 },
    { name: "https://cdn.example.com/show/720p/seg1.ts", startTime: 1600 },
  ];

  test("is the video's own address when it plays a file", () => {
    assert.equal(media.mediaLinkFor({ currentSrc: "https://cdn.example.com/clip.mp4" }, streams), "https://cdn.example.com/clip.mp4");
    assert.equal(media.mediaLinkFor({ currentSrc: "", src: "http://example.com/a.webm" }, []), "http://example.com/a.webm");
  });

  test("is the first playlist the page loaded, for a stream played from memory", () => {
    assert.equal(media.mediaLinkFor({ currentSrc: "blob:https://example.com/1" }, streams), "https://cdn.example.com/show/master.m3u8?token=1");
    assert.equal(media.mediaLinkFor({ currentSrc: "" }, [...streams].reverse()), "https://cdn.example.com/show/master.m3u8?token=1");
  });

  test("leaves out playlists loaded well before the video started (an earlier video on the page)", () => {
    const later = [{ name: "https://example.com/old/master.m3u8", startTime: 100 }, { name: "https://example.com/new/manifest.mpd", startTime: 50_000 }];
    assert.equal(media.mediaLinkFor({ currentSrc: "blob:x", loadStart: 55_000 }, later), "https://example.com/new/manifest.mpd");
    assert.equal(media.mediaLinkFor({ currentSrc: "blob:x", loadStart: 100_000 }, later), null);
  });

  test("is nothing for a protected video, whatever it plays", () => {
    assert.equal(media.mediaLinkFor({ currentSrc: "https://cdn.example.com/clip.mp4", isProtected: true }, streams), null);
    assert.equal(media.mediaLinkFor({ currentSrc: "blob:x", isProtected: true }, streams), null);
  });

  test("is nothing when there's no address or playlist to download", () => {
    assert.equal(media.mediaLinkFor({ currentSrc: "blob:https://example.com/1" }, []), null);
    assert.equal(media.mediaLinkFor({ currentSrc: "data:video/mp4;base64,AAAA" }, streams), null);
    assert.equal(media.mediaLinkFor({ currentSrc: "", src: "" }, [{ name: "https://example.com/a.ts", startTime: 0 }]), null);
  });
});

describe("stream playlists", () => {
  test("are .m3u8 and .mpd web addresses, whatever their query", () => {
    for (const link of ["https://a.example/x/master.m3u8", "https://a.example/x/MANIFEST.MPD?t=1", "http://a.example/live.m3u8#x"]) {
      assert.equal(media.isStreamLink(link), true, link);
    }
    for (const link of ["https://a.example/x.ts", "https://a.example/get?file=x.m3u8", "blob:https://a.example/1", "file:///C:/a.m3u8", "", "nonsense"]) {
      assert.equal(media.isStreamLink(link), false, link);
    }
  });
});

describe("where the button goes", () => {
  const button = { width: 112, height: 32 };

  test("just above the video's top right corner", () => {
    assert.deepEqual(media.buttonPlace(rect(100, 50, 640, 360), button, viewport), { top: 14, left: 628 });
    assert.deepEqual(media.buttonPlace(rect(100, 36, 640, 360), button, viewport), { top: 0, left: 628 });
  });

  test("inside the corner when there's no room above it", () => {
    assert.deepEqual(media.buttonPlace(rect(100, 35, 640, 360), button, viewport), { top: 45, left: 618 });
  });

  test("on screen when the top of the video has scrolled away, but never below it", () => {
    assert.deepEqual(media.buttonPlace(rect(100, -200, 640, 360), button, viewport), { top: 10, left: 618 });
    assert.deepEqual(media.buttonPlace(rect(100, -330, 640, 360), button, viewport), { top: -12, left: 618 });
  });

  test("on screen when the video is wider than the window", () => {
    assert.deepEqual(media.buttonPlace(rect(0, 0, 2000, 720), button, viewport), { top: 10, left: 1158 });
  });

  test("only for videos big enough and on screen", () => {
    assert.equal(media.isBigEnough(rect(0, 0, 640, 360), viewport), true);
    assert.equal(media.isBigEnough(rect(0, 0, 199, 360), viewport), false);
    assert.equal(media.isBigEnough(rect(0, 0, 640, 111), viewport), false);
    assert.equal(media.isBigEnough(rect(0, 800, 640, 360), viewport), false);
    assert.equal(media.isBigEnough(rect(0, -400, 640, 360), viewport), false);
  });

  test("shows while the pointer is over the video", () => {
    assert.equal(media.contains(rect(100, 50, 640, 360), 400, 200), true);
    assert.equal(media.contains(rect(100, 50, 640, 360), 99, 200), false);
  });
});

describe("YouTube", () => {
  test("gets no button, on any of its sites", () => {
    for (const host of ["www.youtube.com", "youtube.com.", "m.YouTube.com", "youtu.be", "www.youtube-nocookie.com"]) {
      assert.equal(media.isNeverHandledHost(host), true, host);
    }
    for (const host of ["notyoutube.com", "youtube.com.example", "example.com", "", undefined]) {
      assert.equal(media.isNeverHandledHost(host), false, String(host));
    }
  });

  test("is the same list as the rest of the extension's", () => {
    assert.deepEqual(media.NEVER_HANDLED, NEVER_HANDLED);
  });
});
