const HOST_NAME = "com.fastdownloadmanager.native";
const DOWNLOAD_DEDUPE_STORAGE_KEY = "fdmDownloadDedupe";
const DOWNLOAD_DEDUPE_WINDOW_MS = 10000;
const handledDownloadIds = new Set();
const recentUrlFilenames = new Map();
let integrationEnabled = false;
let downloadDedupeQueue = Promise.resolve();

chrome.storage.local.get({ integrationEnabled: false }, (settings) => {
  integrationEnabled = settings.integrationEnabled === true;
});

const downloadDedupeReady = new Promise((resolve) => {
  chrome.storage.session.get({ [DOWNLOAD_DEDUPE_STORAGE_KEY]: { ids: [], urlFilenames: [] } }, (stored) => {
    const error = chrome.runtime.lastError;
    if (error) {
      console.error("Could not load browser download deduplication state.", error.message);
      resolve(false);
      return;
    }

    const state = stored[DOWNLOAD_DEDUPE_STORAGE_KEY];
    for (const id of state?.ids || [])
      handledDownloadIds.add(id);
    const now = Date.now();
    for (const entry of state?.urlFilenames || []) {
      if (typeof entry?.key === "string" &&
          Number.isFinite(entry.timestamp) &&
          now - entry.timestamp <= DOWNLOAD_DEDUPE_WINDOW_MS)
        recentUrlFilenames.set(entry.key, entry.timestamp);
    }
    resolve(true);
  });
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "local" && changes.integrationEnabled) {
    integrationEnabled = changes.integrationEnabled.newValue === true;
  }
});

function saveDownloadDedupeState() {
  return new Promise((resolve, reject) => {
    chrome.storage.session.set({
      [DOWNLOAD_DEDUPE_STORAGE_KEY]: {
        ids: [...handledDownloadIds],
        urlFilenames: [...recentUrlFilenames].map(([key, timestamp]) => ({ key, timestamp }))
      }
    }, () => {
      const error = chrome.runtime.lastError;
      if (error) {
        reject(new Error(error.message));
        return;
      }
      resolve();
    });
  });
}

async function reserveDownloadForHandoff(download) {
  if (!await downloadDedupeReady)
    return false;
  const previous = downloadDedupeQueue;
  let releaseQueue;
  downloadDedupeQueue = new Promise((resolve) => {
    releaseQueue = resolve;
  });
  await previous;

  try {
    const id = download.id;
    const key = `${download.url}\n${download.filename || ""}`;
    const now = Date.now();
    for (const [recentKey, timestamp] of recentUrlFilenames) {
      if (now - timestamp > DOWNLOAD_DEDUPE_WINDOW_MS)
        recentUrlFilenames.delete(recentKey);
    }

    if (handledDownloadIds.has(id) || recentUrlFilenames.has(key))
      return false;

    handledDownloadIds.add(id);
    recentUrlFilenames.set(key, now);
    await saveDownloadDedupeState();
    return true;
  } finally {
    releaseQueue();
  }
}

function sendToLocalHttp(payload) {
  return fetch("http://127.0.0.1:45892/download", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload)
    }).then(async (response) => {
      let result;
      try {
        result = await response.json();
      } catch {
        throw new Error(`Local bridge returned HTTP ${response.status} without a valid response.`);
      }
      if (!response.ok || result?.accepted !== true) {
        throw new Error(result?.error || `Local bridge returned HTTP ${response.status}.`);
      }
      return result;
    });
}

function showDownloadStartedToast(filename) {
  const displayName = typeof filename === "string" ? filename.trim() : "";
  const message = displayName
    ? `Download started: ${displayName}`
    : "Download started in Fast Download Manager";

  chrome.action.setBadgeBackgroundColor({ color: "#238636" });
  chrome.action.setBadgeText({ text: "✓" });
  setTimeout(() => chrome.action.setBadgeText({ text: "" }), 2000);

  const notificationId = `fdm-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
  chrome.notifications.create(notificationId, {
    type: "basic",
    iconUrl: chrome.runtime.getURL("icons/icon128.png"),
    title: "Fast Download Manager",
    message
  }, () => {
    if (chrome.runtime.lastError)
      return;
    setTimeout(() => chrome.notifications.clear(notificationId), 2000);
  });
}

function isSupportedHandoffUrl(action, url) {
  if (typeof url !== "string")
    return false;
  if (action === "download_torrent" && /^magnet:\?/i.test(url))
    return true;
  try {
    const parsedUrl = new URL(url);
    if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:")
      return false;
    return action !== "download_torrent" || parsedUrl.pathname.toLowerCase().endsWith(".torrent");
  } catch {
    return false;
  }
}

function sendToNative(payload, sendResponse) {
  if (!isSupportedHandoffUrl(payload.action, payload.url)) {
    sendResponse({ accepted: false, error: "Only HTTP/HTTPS downloads, .torrent files, and magnet links are accepted." });
    return;
  }

  let responseSent = false;
  const respond = (response) => {
    if (responseSent)
      return;
    responseSent = true;
    if (response?.accepted === true)
      showDownloadStartedToast(payload.fileName);
    sendResponse(response);
  };

  try {
    sendToLocalHttp(payload).then(respond).catch((httpError) => {
      try {
        chrome.runtime.sendNativeMessage(HOST_NAME, payload, (response) => {
          const nativeError = chrome.runtime.lastError?.message;
          if (nativeError) {
            respond({
              accepted: false,
              error: `Loopback bridge failed: ${httpError.message}. Native Messaging failed: ${nativeError}`
            });
            return;
          }
          respond(response || { accepted: false, error: "The desktop app returned no response." });
        });
      } catch (nativeError) {
        respond({
          accepted: false,
          error: `Loopback bridge failed: ${httpError.message}. Native Messaging failed: ${nativeError.message}`
        });
      }
    });
  } catch (httpError) {
    try {
      chrome.runtime.sendNativeMessage(HOST_NAME, payload, (response) => {
        const nativeError = chrome.runtime.lastError?.message;
        if (nativeError) {
          respond({ accepted: false, error: `Native Messaging failed: ${nativeError}` });
          return;
        }
        respond(response || { accepted: false, error: `Loopback bridge failed: ${httpError.message}` });
      });
    } catch (nativeError) {
      respond({ accepted: false, error: `Loopback bridge failed: ${httpError.message}. Native Messaging failed: ${nativeError.message}` });
    }
  }
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!integrationEnabled || message?.type !== "downloadMedia" || !message.payload) {
    sendResponse({ accepted: false, error: "Browser integration is disabled or the request is invalid." });
    return;
  }

  const payload = {
    action: message.payload.action,
    url: message.payload.url,
    pageUrl: message.payload.pageUrl || sender.tab?.url || "",
    fileName: message.payload.fileName || "",
    quality: message.payload.quality || "",
    referer: message.payload.referer || sender.tab?.url || "",
    userAgent: navigator.userAgent
  };
  sendToNative(payload, sendResponse);
  return true;
});

chrome.downloads.onCreated.addListener((download) => {
  if (download.state !== "in_progress" ||
      download.byExtensionId ||
      !download.url ||
      (!download.url.startsWith("http://") && !download.url.startsWith("https://"))) {
    return;
  }

  const startMs = Date.parse(download.startTime);
  if (Number.isNaN(startMs) || Date.now() - startMs > 15000)
    return;

  if (!integrationEnabled || !isSupportedHandoffUrl("download", download.url))
    return;

  const fileName = download.filename || (() => {
    try {
      return decodeURIComponent(new URL(download.url).pathname.split("/").pop() || "");
    } catch {
      return "";
    }
  })();
  void reserveDownloadForHandoff(download).then((reserved) => {
    if (!reserved)
      return;

    const action = /\.torrent(?:$|[?#])/i.test(download.url) ? "download_torrent" : "download";
    sendToNative({
      action,
      url: download.url,
      pageUrl: download.referrer || "",
      fileName,
      quality: "",
      referer: download.referrer || "",
      userAgent: navigator.userAgent
    }, (response) => {
      if (response?.accepted === true) {
        chrome.downloads.cancel(download.id, () => {
          void chrome.runtime.lastError;
        });
      }
    });
  }).catch((error) => {
    console.error("Could not reserve browser download for handoff.", error);
  });
});
