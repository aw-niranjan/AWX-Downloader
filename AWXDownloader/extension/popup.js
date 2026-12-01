// AWX Downloader Integration: toolbar popup.

const $ = (id) => document.getElementById(id);

function showMessage(text) {
  $('message').textContent = text;
  $('message').hidden = !text;
}

function formatSize(bytes) {
  if (!bytes) return '';
  const units = ['B', 'KB', 'MB', 'GB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return ` · ${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}

function renderMedia(entries, tab) {
  const list = $('media');
  list.replaceChildren();
  $('empty').hidden = entries.length > 0;

  for (const entry of entries) {
    const name = document.createElement('div');
    name.className = 'name';
    name.textContent = entry.name;
    name.title = entry.url;

    const kind = document.createElement('div');
    kind.className = 'kind';
    kind.textContent = entry.label + formatSize(entry.size);

    const text = document.createElement('div');
    text.className = 'entry';
    text.append(name, kind);

    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = 'Download';
    button.addEventListener('click', async () => {
      button.disabled = true;
      showMessage('');
      const reply = await chrome.runtime.sendMessage({ cmd: 'download', entry, pageUrl: tab.url, pageTitle: tab.title });
      if (reply?.ok) {
        button.textContent = 'Sent';
      } else {
        button.disabled = false;
        showMessage(reply?.error || 'AWX Downloader could not take this download.');
      }
    });

    const row = document.createElement('li');
    row.append(text, button);
    list.append(row);
  }
}

async function start() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  const state = await chrome.runtime.sendMessage({ cmd: 'state', tabId: tab?.id });

  const status = $('status');
  if (state.app.ok) {
    status.textContent = 'Connected';
    status.className = 'status ok';
  } else if (state.app.helperMissing) {
    status.textContent = 'Helper not set up';
    status.className = 'status off';
    showMessage('Run install-browser-integration.ps1 from the AWX Downloader folder, then restart the browser.');
  } else {
    // Not an error: the helper starts the app when a download is sent.
    status.textContent = 'App not running';
    status.className = 'status';
  }

  $('capture').checked = state.capture;
  $('capture').addEventListener('change', (event) =>
    chrome.runtime.sendMessage({ cmd: 'setCapture', value: event.target.checked }));

  $('pageButton').checked = state.pageButton !== false;
  $('pageButton').addEventListener('change', (event) =>
    chrome.runtime.sendMessage({ cmd: 'setPageButton', value: event.target.checked }));

  if (siteForbidsDownloads(tab?.url)) {
    // Say why nothing is offered, instead of an empty list that looks like a fault.
    $('media').replaceChildren();
    $('empty').hidden = false;
    $('empty').textContent =
      'YouTube does not allow its videos to be downloaded by other apps, so AWX Downloader does not offer them. ' +
      'YouTube Premium has its own offline downloads.';
    return;
  }

  renderMedia(state.media, tab ?? {});
}

// Sites whose terms do not allow other software to download their videos.
const NO_DOWNLOAD_SITES = [/(^|\.)youtube\.com$/, /(^|\.)youtu\.be$/, /(^|\.)youtube-nocookie\.com$/];

function siteForbidsDownloads(url) {
  try {
    const host = new URL(url).hostname;
    return NO_DOWNLOAD_SITES.some((pattern) => pattern.test(host));
  } catch {
    return false;
  }
}

start().catch((error) => showMessage(String(error?.message ?? error)));
