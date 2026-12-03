(() => {
  const overlayByVideo = new WeakMap();
  const dismissedVideos = new WeakSet();
  const detectedMediaUrls = new Set();
  const openCardRefreshers = new Map();
  const openCardClosers = new Map();
  const videoSitePattern = /(^|\.)((youtube\.com)|(youtu\.be)|(vimeo\.com)|(x\.com)|(twitter\.com)|(instagram\.com)|(facebook\.com)|(fb\.watch)|(tiktok\.com)|(dailymotion\.com)|(twitch\.tv)|(reddit\.com)|(streamable\.com))$/i;
  const mediaSuffixPattern = /\.(mp4|webm|m3u8|mpd|ts)(?:$|[?#])/i;

  function isVideoPage() {
    return videoSitePattern.test(location.hostname);
  }

  function getVideoUrls(video) {
    if (!video) return [];
    const candidates = [video.currentSrc, video.src];
    for (const source of video.querySelectorAll("source[src]")) {
      candidates.push(source.src);
    }

    return [...new Set(candidates
      .filter(Boolean)
      .map((value) => {
        try {
          return new URL(value, location.href).href;
        } catch {
          return "";
        }
      })
      .filter((value) => /^https?:/i.test(value)))];
  }

  function getBadge(url, video) {
    const match = url.match(/\.([a-z0-9]+)(?:$|[?#])/i);
    const extension = match ? match[1].toUpperCase() : "";
    if (extension === "M3U8") return "HLS";
    if (extension === "MPD") return "DASH";
    if (extension === "MP4" || extension === "WEBM") return extension;
    const type = video?.currentSrc === url ? video.getAttribute("type") || "" : "";
    if (type.includes("mpegurl")) return "HLS";
    if (type.includes("dash+xml")) return "DASH";
    return "STREAM";
  }

  function addText(parent, tagName, className, text) {
    const element = document.createElement(tagName);
    if (className) element.className = className;
    element.textContent = text;
    parent.append(element);
    return element;
  }

  const toastTimers = new WeakMap();

  function hasExtensionRuntime() {
    return typeof chrome !== "undefined" && Boolean(chrome.runtime?.id);
  }

  function showToast(panel, message, isError = false, duration = 3500) {
    let toast = panel.querySelector(".fdm-toast");
    if (!toast) {
      toast = document.createElement("div");
      toast.className = "fdm-toast";
      toast.setAttribute("role", "status");
      toast.setAttribute("aria-live", "polite");
      panel.append(toast);
    }

    clearTimeout(toastTimers.get(toast));
    toast.textContent = message;
    toast.dataset.error = isError ? "true" : "false";
    toast.hidden = false;
    toastTimers.set(toast, setTimeout(() => {
      toast.remove();
      toastTimers.delete(toast);
    }, duration));
  }

  function collapseAllCards() {
    for (const close of [...openCardClosers.values()])
      close();
  }

  function sendDownload(action, url, quality, fileName, panel) {
    if (!hasExtensionRuntime()) {
      showToast(panel, "Extension reloaded — refresh this page", true);
      return;
    }

    try {
      chrome.runtime.sendMessage({
        type: "downloadMedia",
        payload: {
          action,
          url,
          pageUrl: location.href,
          fileName,
          quality,
          referer: location.href
        }
      }, (response) => {
        if (!hasExtensionRuntime()) {
          showToast(panel, "Extension reloaded — refresh this page", true);
          return;
        }
        const runtimeError = chrome.runtime.lastError?.message;
        if (runtimeError || response?.accepted !== true) {
          showToast(panel, runtimeError || response?.error || "Fast Download Manager did not accept the request.", true);
          return;
        }
      });
    } catch {
      showToast(panel, !hasExtensionRuntime()
        ? "Extension reloaded — refresh this page"
        : "Could not contact Fast Download Manager.",
      true);
    }
  }

  function addQualityOptions(card, collapseMenu, panel) {
    const title = document.createElement("div");
    title.className = "fdm-heading";
    title.textContent = "Choose video quality";
    card.append(title);

    const choices = [
      ["Best Quality (MP4)", "best"],
      ["8K Ultra HD (4320p)", "4320p"],
      ["4K Ultra HD (2160p)", "2160p"],
      ["2K Quad HD (1440p)", "1440p"],
      ["1080p Full HD", "1080p"],
      ["720p HD", "720p"],
      ["480p", "480p"],
      ["Audio Only (MP3)", "mp3"]
    ];
    for (const [label, quality] of choices) {
      const option = addText(card, "button", "fdm-option", label);
      option.type = "button";
      option.addEventListener("click", () => {
        collapseMenu(true);
        sendDownload("ytdlp", location.href, quality, document.title, panel);
      });
    }
  }

  function addDirectOptions(card, video, collapseMenu, panel) {
    const urls = [...new Set([...getVideoUrls(video), ...detectedMediaUrls])];
    const detected = urls.filter((url) => mediaSuffixPattern.test(url));
    const candidates = detected.length ? detected : getVideoUrls(video);
    if (!candidates.length) {
      addText(card, "div", "fdm-empty", "No direct video stream URL is exposed by this player.");
      return;
    }

    addText(card, "div", "fdm-heading", "Detected streams");
    appendStreamOptions(card, candidates, video, collapseMenu, panel);
  }

  function addDetectedStreamOptions(card, video, collapseMenu, panel) {
    const candidates = [...new Set([
      ...getVideoUrls(video).filter((url) => mediaSuffixPattern.test(url)),
      ...detectedMediaUrls
    ])];
    if (!candidates.length) return;

    addText(card, "div", "fdm-heading", "Detected page streams");
    appendStreamOptions(card, candidates, video, collapseMenu, panel);
  }

  function appendStreamOptions(card, candidates, video, collapseMenu, panel) {
    for (const url of candidates) {
      const row = document.createElement("div");
      row.className = "fdm-stream-row";
      const details = document.createElement("div");
      details.className = "fdm-stream-details";
      addText(details, "span", "fdm-badge", getBadge(url, video));
      addText(details, "span", "fdm-size", "Size unavailable");
      row.append(details);

      const action = /\.(m3u8|mpd)(?:$|[?#])/i.test(url) ? "ytdlp" : "download";
      const button = addText(row, "button", "fdm-option fdm-stream-button", action === "ytdlp" ? "Grab stream" : "Download");
      button.type = "button";
      button.addEventListener("click", () => {
        collapseMenu(true);
        sendDownload(action, url, "best", document.title, panel);
      });
      card.append(row);
    }
  }

  function clampToViewport(position, elementSize, viewportSize) {
    return Math.min(Math.max(12, position), Math.max(12, viewportSize - elementSize - 12));
  }

  function positionDropdown(host) {
    const dropdown = host.fdmDropdown;
    const pill = host.fdmPill;
    if (!dropdown || !pill || dropdown.hidden) return;

    const pillBounds = pill.getBoundingClientRect();
    const dropdownBounds = dropdown.getBoundingClientRect();
    const left = clampToViewport(pillBounds.right - dropdownBounds.width, dropdownBounds.width, window.innerWidth);
    let targetTop = pillBounds.bottom + 8;
    if (targetTop + dropdownBounds.height > window.innerHeight - 12 &&
        pillBounds.top - dropdownBounds.height - 8 >= 12)
      targetTop = pillBounds.top - dropdownBounds.height - 8;
    const top = clampToViewport(targetTop, dropdownBounds.height, window.innerHeight);
    const hostLeft = Number.parseFloat(host.style.left) || 0;
    const hostTop = Number.parseFloat(host.style.top) || 0;
    dropdown.style.left = `${left - hostLeft}px`;
    dropdown.style.right = "auto";
    dropdown.style.top = `${top - hostTop}px`;
    dropdown.style.bottom = "auto";
  }

  function positionOverlay(host, video) {
    if (document.fullscreenElement || !video || !video.isConnected) {
      host.style.display = "none";
      const close = openCardClosers.get(host);
      if (close) close();
      return;
    }

    const bounds = video.getBoundingClientRect();
    const visible = bounds.width >= 40 && bounds.height >= 40 &&
      bounds.right > 0 && bounds.bottom > 0 &&
      bounds.left < window.innerWidth && bounds.top < window.innerHeight;
    if (!visible) {
      host.style.display = "none";
      const close = openCardClosers.get(host);
      if (close) close();
      return;
    }

    host.style.display = "";
    const pillBounds = host.fdmPill.getBoundingClientRect();
    const left = clampToViewport(bounds.right - pillBounds.width - 12, pillBounds.width, window.innerWidth);
    const top = clampToViewport(bounds.top + 12, pillBounds.height, window.innerHeight);
    host.style.top = `${top}px`;
    host.style.left = `${left}px`;
    host.style.right = "auto";
    positionDropdown(host);
  }

  function createOverlay(video) {
    if (overlayByVideo.has(video) || dismissedVideos.has(video)) return;

    const host = document.createElement("div");
    host.className = "fdm-overlay-host";
    host.fdmVideo = video;
    const shadow = host.attachShadow({ mode: "closed" });
    const stylesheet = document.createElement("link");
    stylesheet.rel = "stylesheet";
    stylesheet.href = chrome.runtime.getURL("content.css");
    shadow.append(stylesheet);

    const panel = document.createElement("section");
    panel.className = "fdm-panel";
    const pill = document.createElement("div");
    pill.className = "fdm-pill";
    const openButton = addText(pill, "button", "fdm-main-button", "⬇ Download this video");
    const defaultButtonLabel = "⬇ Download this video";
    openButton.type = "button";
    const closeButton = addText(pill, "button", "fdm-close-button", "×");
    closeButton.type = "button";
    closeButton.setAttribute("aria-label", "Dismiss video download panel");
    panel.append(pill);

    const card = document.createElement("div");
    card.className = "fdm-card";
    card.hidden = true;
    card.style.display = "none";
    const dropdown = card;
    host.fdmPill = pill;
    host.fdmButton = openButton;
    host.fdmDropdown = dropdown;
    panel.append(card);
    shadow.append(panel);
    document.documentElement.append(host);
    overlayByVideo.set(video, host);
    positionOverlay(host, video);

    let isMenuOpen = false;
    let restoreLabelTimer = 0;
    let clearToastTimer = 0;
    const collapseMenu = (showSent = false) => {
      isMenuOpen = false;
      dropdown.hidden = true;
      dropdown.style.display = "none";
      dropdown.classList.remove("open");
      openCardClosers.delete(host);
      openCardRefreshers.delete(host);

      clearTimeout(restoreLabelTimer);
      if (showSent) {
        openButton.textContent = "✓ Sent to Fast Download Manager";
        restoreLabelTimer = setTimeout(() => {
          openButton.textContent = defaultButtonLabel;
        }, 2000);
      } else {
        openButton.textContent = defaultButtonLabel;
      }

      const toast = panel.querySelector(".fdm-toast");
      if (toast) {
        clearTimeout(toastTimers.get(toast));
        clearTimeout(clearToastTimer);
        clearToastTimer = setTimeout(() => {
          toast.remove();
          toastTimers.delete(toast);
        }, 2000);
      }
    };
    const refreshCard = () => {
      card.replaceChildren();
      if (isVideoPage()) {
        addQualityOptions(card, collapseMenu, panel);
        addDetectedStreamOptions(card, video, collapseMenu, panel);
      } else {
        addDirectOptions(card, video, collapseMenu, panel);
      }
    };
    openButton.addEventListener("click", () => {
      if (isMenuOpen) {
        collapseMenu();
        return;
      }
      clearTimeout(restoreLabelTimer);
      openButton.textContent = defaultButtonLabel;
      isMenuOpen = true;
      card.hidden = false;
      card.style.display = "grid";
      card.classList.add("open");
      openCardClosers.set(host, () => collapseMenu());
      openCardRefreshers.set(host, refreshCard);
      refreshCard();
      positionOverlay(host, video);
    });

    closeButton.addEventListener("click", () => {
      collapseMenu();
      dismissedVideos.add(video);
      host.remove();
      overlayByVideo.delete(video);
    });

    const updatePosition = () => positionOverlay(host, video);
    stylesheet.addEventListener("load", updatePosition, { once: true });
    video.addEventListener("play", updatePosition);
    video.addEventListener("loadedmetadata", updatePosition);
    video.addEventListener("pause", updatePosition);
    video.addEventListener("ended", updatePosition);
    window.addEventListener("scroll", updatePosition, { passive: true });
    window.addEventListener("resize", updatePosition, { passive: true });
  }

  function scan(root = document) {
    if (root instanceof HTMLVideoElement) {
      createOverlay(root);
      return;
    }
    if (!(root instanceof Element || root instanceof Document)) return;
    const videos = root.querySelectorAll("video");
    for (const video of videos) createOverlay(video);
  }

  function addResourceEntries(entries) {
    let foundNewMedia = false;
    for (const entry of entries) {
      try {
        const url = new URL(entry.name, location.href);
        if ((url.protocol === "http:" || url.protocol === "https:") &&
            mediaSuffixPattern.test(url.href) &&
            !detectedMediaUrls.has(url.href)) {
          detectedMediaUrls.add(url.href);
          foundNewMedia = true;
        }
      } catch {
        continue;
      }
    }

    if (foundNewMedia) {
      for (const [host, refresh] of openCardRefreshers) {
        if (!host.isConnected) {
          openCardRefreshers.delete(host);
          continue;
        }
        refresh();
      }
    }
  }

  addResourceEntries(performance.getEntriesByType("resource"));
  if (typeof PerformanceObserver !== "undefined") {
    const performanceObserver = new PerformanceObserver((list) => addResourceEntries(list.getEntries()));
    performanceObserver.observe({ type: "resource", buffered: true });
  }

  document.addEventListener("pointerdown", (event) => {
    for (const [host, close] of [...openCardClosers]) {
      if (!host.contains(event.target))
        close();
    }
  }, true);
  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape")
      collapseAllCards();
  });
  document.addEventListener("visibilitychange", () => {
    if (document.hidden)
      collapseAllCards();
  });
  window.addEventListener("blur", collapseAllCards);
  document.addEventListener("fullscreenchange", () => {
    for (const host of document.querySelectorAll(".fdm-overlay-host"))
      positionOverlay(host, host.fdmVideo);
  });

  document.addEventListener("click", (event) => {
    const target = event.target instanceof Element ? event.target.closest("a[href]") : null;
    if (!target || !hasExtensionRuntime())
      return;

    const url = target.href;
    const isMagnet = /^magnet:\?/i.test(url);
    let isTorrentFile = false;
    try {
      isTorrentFile = new URL(url).pathname.toLowerCase().endsWith(".torrent");
    } catch {
      return;
    }
    if (!isMagnet && !isTorrentFile)
      return;

    event.preventDefault();
    event.stopPropagation();
    try {
      chrome.runtime.sendMessage({
        type: "downloadMedia",
        payload: {
          action: "download_torrent",
          url,
          pageUrl: location.href,
          fileName: target.getAttribute("download") || "",
          quality: "",
          referer: location.href
        }
      }, (response) => {
        if (chrome.runtime.lastError || response?.accepted !== true)
          console.warn("Fast Download Manager could not accept the torrent link.", chrome.runtime.lastError?.message || response?.error);
      });
    } catch (error) {
      console.warn("Fast Download Manager could not accept the torrent link.", error);
    }
  }, true);

  scan();
  const observer = new MutationObserver((mutations) => {
    for (const mutation of mutations) {
      for (const node of mutation.addedNodes) scan(node);
    }
  });
  observer.observe(document.documentElement, { childList: true, subtree: true });
})();
