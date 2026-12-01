// AWX Downloader Integration: runs inside web pages.
//
// 1. Collects the links on a page (or in the selected text) when asked from the right-click menu.
// 2. Shows a small "Download video" button over a video while the pointer is on it.
//
// It reads nothing else from the page and changes nothing in it. The button lives in a closed
// shadow root, so page styles cannot alter it and page scripts cannot reach into it.

(() => {
  const MAX_LINKS = 2000;
  const MIN_VIDEO_WIDTH = 240;
  const MIN_VIDEO_HEIGHT = 135;

  // Sites whose terms do not allow other software to download their videos: no button there.
  const NO_DOWNLOAD_SITES = [/(^|\.)youtube\.com$/, /(^|\.)youtu\.be$/, /(^|\.)youtube-nocookie\.com$/];
  const siteForbidsDownloads = NO_DOWNLOAD_SITES.some((pattern) => pattern.test(location.hostname));

  // ---- 1. links ----------------------------------------------------------------------------

  function collectLinks(selectionOnly) {
    // The selected text as ranges; a link counts when any part of it lies inside one of them.
    let ranges = null;
    if (selectionOnly) {
      const selection = window.getSelection();
      ranges = [];
      for (let i = 0; i < (selection?.rangeCount ?? 0); i++) {
        const range = selection.getRangeAt(i);
        if (!range.collapsed) ranges.push(range);
      }
    }
    const here = location.href.split('#')[0];
    const found = new Set();
    for (const link of document.links) {
      if (found.size >= MAX_LINKS) break;
      if (link.protocol !== 'http:' && link.protocol !== 'https:') continue;
      if (ranges && !ranges.some((range) => range.intersectsNode(link))) continue;
      const address = link.href.split('#')[0];
      if (address !== here) found.add(address); // links to another part of this same page are not downloads
    }
    return [...found];
  }

  chrome.runtime.onMessage.addListener((message, _sender, respond) => {
    if (message?.cmd === 'collectLinks') respond({ links: collectLinks(Boolean(message.selectionOnly)) });
  });

  // ---- 2. the button over videos -------------------------------------------------------------

  if (siteForbidsDownloads) return;

  let enabled = true;
  chrome.storage.local.get({ pageButton: true }).then((stored) => { enabled = stored.pageButton; }).catch(() => {});
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== 'local' || !changes.pageButton) return;
    enabled = changes.pageButton.newValue !== false;
    if (!enabled) hide();
  });

  let host = null;
  let panel = null;
  let button = null;
  let list = null;
  let video = null;
  let hideTimer = 0;

  function buildUi() {
    host = document.createElement('div');
    host.style.cssText = 'all: initial; position: fixed; z-index: 2147483647; display: none;';
    const root = host.attachShadow({ mode: 'closed' });

    const style = document.createElement('style');
    style.textContent = `
      :host { all: initial; }
      .panel { font: 13px/1.4 "Segoe UI", system-ui, sans-serif; color: #fff; }
      button { all: unset; box-sizing: border-box; cursor: pointer; font: inherit; }
      .main { display: inline-flex; align-items: center; gap: 7px; padding: 7px 12px; border-radius: 6px;
              background: #0f766e; color: #fff; font-weight: 600; box-shadow: 0 2px 8px rgba(0, 0, 0, .35); }
      .main:hover { background: #115e59; }
      .main:focus-visible, .item:focus-visible { outline: 2px solid #fff; outline-offset: 2px; }
      .list { margin-top: 6px; min-width: 240px; max-width: 360px; max-height: 240px; overflow-y: auto; border-radius: 6px;
              background: #1c2128; box-shadow: 0 2px 10px rgba(0, 0, 0, .4); }
      .item { display: block; width: 100%; padding: 8px 12px; border-top: 1px solid #333a44; }
      .item:first-child { border-top: 0; }
      .item:hover { background: #262c35; }
      .name { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
      .kind { display: block; font-size: 12px; color: #a3acba; }
      .note { padding: 9px 12px; color: #eceff3; }
    `;

    panel = document.createElement('div');
    panel.className = 'panel';
    button = document.createElement('button');
    button.className = 'main';
    button.type = 'button';
    button.textContent = 'Download video';
    button.addEventListener('click', onButtonClick);
    list = document.createElement('div');
    list.className = 'list';
    list.hidden = true;
    panel.append(button, list);
    root.append(style, panel);

    host.addEventListener('mouseenter', () => clearTimeout(hideTimer));
    host.addEventListener('mouseleave', scheduleHide);
    placeHost();
  }

  // In full screen the browser draws only the full-screen element and what is inside it, so the
  // button has to live inside that element while it lasts. A <video> that is itself full screen
  // cannot hold other elements, so there the button cannot be shown.
  function placeHost() {
    if (!host) return;
    const fullScreen = document.fullscreenElement;
    const home = fullScreen && !(fullScreen instanceof HTMLVideoElement) ? fullScreen : document.documentElement;
    if (host.parentNode !== home) home.append(host);
  }

  document.addEventListener('fullscreenchange', () => {
    hide(); // the video has moved and resized; the next pointer movement shows the button again
    placeHost();
  });

  function show(target) {
    if (!host) buildUi();
    placeHost();
    clearTimeout(hideTimer);
    if (video !== target) {
      video = target;
      button.textContent = 'Download video';
      list.hidden = true;
      list.replaceChildren();
    }
    const box = target.getBoundingClientRect();
    host.style.left = `${Math.max(8, box.left + 10)}px`;
    host.style.top = `${Math.max(8, box.top + 10)}px`;
    host.style.display = 'block';
  }

  function hide() {
    clearTimeout(hideTimer);
    if (host) host.style.display = 'none';
    video = null;
  }

  function scheduleHide() {
    clearTimeout(hideTimer);
    hideTimer = setTimeout(hide, 900);
  }

  // Players usually cover the <video> with their own controls, so look through everything under the pointer.
  function videoAt(x, y) {
    for (const element of document.elementsFromPoint(x, y)) {
      if (!(element instanceof HTMLVideoElement)) continue;
      const box = element.getBoundingClientRect();
      if (box.width >= MIN_VIDEO_WIDTH && box.height >= MIN_VIDEO_HEIGHT) return element;
    }
    return null;
  }

  let lastCheck = 0;
  document.addEventListener('mousemove', (event) => {
    if (!enabled) return;
    const now = Date.now();
    if (now - lastCheck < 200) return; // a few checks a second is plenty
    lastCheck = now;
    if (host && event.composedPath().includes(host)) return;
    const found = videoAt(event.clientX, event.clientY);
    if (found) show(found);
    else if (video) scheduleHide();
  }, { passive: true });

  // The button is positioned once; if the page moves under it, take it away rather than leave it stranded.
  window.addEventListener('scroll', () => { if (video) hide(); }, { passive: true, capture: true });

  function kindOf(address) {
    const path = new URL(address).pathname.toLowerCase();
    return path.endsWith('.m3u8') ? 'hls' : path.endsWith('.mpd') ? 'dash' : 'file';
  }

  async function onButtonClick() {
    const target = video;
    if (!target) return;
    button.textContent = 'Looking…';

    let entries = [];
    try {
      entries = (await chrome.runtime.sendMessage({ cmd: 'pageMedia' }))?.media ?? [];
    } catch {
      // The extension was reloaded or removed while this page stayed open.
      showNote('Reload this page to use AWX Downloader here.');
      return;
    }

    // A video playing straight from a web address can be downloaded as it is.
    const direct = target.currentSrc;
    if (/^https?:/i.test(direct) && !entries.some((entry) => entry.url === direct)) {
      entries.unshift({ url: direct, kind: kindOf(direct), label: 'This video', name: decodeURIComponent(new URL(direct).pathname.split('/').pop() || 'video') });
    }

    if (entries.length === 0) {
      showNote('No downloadable video was found. Start playing it and try again. Protected videos cannot be downloaded.');
    } else if (entries.length === 1) {
      await send(entries[0]);
    } else {
      button.textContent = 'Choose a video';
      list.replaceChildren(...entries.map((entry) => {
        const name = document.createElement('span');
        name.className = 'name';
        name.textContent = entry.name;
        const kind = document.createElement('span');
        kind.className = 'kind';
        kind.textContent = entry.label;
        const item = document.createElement('button');
        item.className = 'item';
        item.type = 'button';
        item.title = entry.url;
        item.append(name, kind);
        item.addEventListener('click', () => send(entry));
        return item;
      }));
      list.hidden = false;
    }
  }

  function showNote(text) {
    button.textContent = 'Download video';
    const note = document.createElement('div');
    note.className = 'note';
    note.textContent = text;
    list.replaceChildren(note);
    list.hidden = false;
  }

  async function send(entry) {
    button.textContent = 'Sending…';
    list.hidden = true;
    let reply;
    try {
      reply = await chrome.runtime.sendMessage({ cmd: 'download', entry, pageUrl: location.href, pageTitle: document.title });
    } catch (error) {
      reply = { ok: false, error: String(error?.message ?? error) };
    }
    if (reply?.ok) {
      button.textContent = 'Sent to AWX Downloader';
      scheduleHide();
    } else {
      showNote(reply?.error || 'AWX Downloader could not take this download.');
    }
  }
})();
