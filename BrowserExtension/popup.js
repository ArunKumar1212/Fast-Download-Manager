const enabled = document.getElementById("enabled");
const status = document.getElementById("status");

chrome.storage.local.get({ integrationEnabled: false }, (settings) => {
  enabled.checked = settings.integrationEnabled;
  status.textContent = settings.integrationEnabled ? "Integration is enabled." : "Integration is disabled.";
});

enabled.addEventListener("change", () => {
  chrome.storage.local.set({ integrationEnabled: enabled.checked }, () => {
    status.textContent = enabled.checked ? "Integration is enabled." : "Integration is disabled.";
  });
});
