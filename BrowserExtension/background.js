const HOST_NAME = "com.fastdownloadmanager.native";
let integrationEnabled = false;

chrome.storage.local.get({ integrationEnabled: false }, (settings) => {
  integrationEnabled = settings.integrationEnabled === true;
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "local" && changes.integrationEnabled) {
    integrationEnabled = changes.integrationEnabled.newValue === true;
  }
});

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
  if (!integrationEnabled || !isSupportedHandoffUrl("download", download.url)) {
    return;
  }

  const fileName = download.filename || (() => {
    try {
      return decodeURIComponent(new URL(download.url).pathname.split("/").pop() || "");
    } catch {
      return "";
    }
  })();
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
});
