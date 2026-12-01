// AWX Downloader Integration: background service worker.
//
// 1. Hands file downloads over to the AWX Downloader desktop app.
// 2. Notices video and audio streams that pages load, so the popup can offer them.
// 3. Adds "Download with AWX Downloader" to the right-click menu.
//
// The desktop app is reached through a native-messaging helper registered as HOST.

const HOST = 'com.analyticaworks.awxdownloader';

const DEFAULTS = {
  capture: true,
  minSizeKB: 300,
  extensions: [
    'zip', 'rar', '7z', 'gz', 'bz2', 'xz', 'tar', 'iso', 'img',
    'exe', 'msi', 'msix', 'dmg', 'pkg', 'deb', 'rpm', 'apk',
    'mp4', 'mkv', 'webm', 'mov', 'avi', 'wmv', 'flv', 'm4v',
    'mp3', 'm4a', 'flac', 'wav', 'ogg', 'aac',
    'pdf', 'epub', 'bin',
  ],
};

const MAX_MEDIA_PER_TAB = 25;
const MIN_DIRECT_MEDIA_BYTES = 1024 * 1024;
// Pieces of a stream, not something a person would download on their own.
const FRAGMENT_EXTENSIONS = ['ts', 'm4s', 'm4f', 'cmfv', 'cmfa', 'aac', 'vtt', 'key'];

async function getSettings() {
  return { ...DEFAULTS, ...(await chrome.storage.local.get(Object.keys(DEFAULTS))) };
}

// ---- talking to the desktop app ----------------------------------------------------------

async function sendToApp(message) {
  try {
    const reply = await chrome.runtime.sendNativeMessage(HOST, message);
    return reply ?? { ok: false, error: 'The AWX Downloader helper did not answer.' };
  } catch (error) {
    const text = String(error?.message ?? error);
    const missing = /not found|forbidden/i.test(text);
    return {
      ok: false,
      helperMissing: missing,
      error: missing ? 'The AWX Downloader helper is not set up for this browser yet.' : text,
    };
  }
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join('; ');
  } catch {
    return '';
  }
}

async function handOver({ url, fileName = '', referrer = '', kind = 'file', pageTitle = '' }) {
  return sendToApp({
    type: 'add',
    url,
    fileName,
    kind,
    pageTitle,
    referrer,
    cookies: await cookieHeader(url),
    userAgent: navigator.userAgent,
  });
}

function extensionOf(pathOrName) {
  const name = pathOrName.split(/[\\/]/).pop() ?? '';
  const dot = name.lastIndexOf('.');
  return dot > 0 ? name.slice(dot + 1).toLowerCase() : '';
}

// ---- 1. file downloads -------------------------------------------------------------------

chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  suggest(); // keep the browser's own file name; the decision below is made separately
  captureDownload(item).catch((error) => console.warn('AWX Downloader: capture failed', error));
});

async function captureDownload(item) {
  // Downloads this extension started are the fallback below; never loop on them.
  if (item.byExtensionId === chrome.runtime.id) return;

  const settings = await getSettings();
  const url = item.finalUrl || item.url;
  if (!settings.capture || !/^https?:/i.test(url)) return;

  const fileName = (item.filename || '').split(/[\\/]/).pop();
  if (!settings.extensions.includes(extensionOf(fileName))) return;
  if (item.totalBytes > 0 && item.totalBytes < settings.minSizeKB * 1024) return;

  await chrome.downloads.cancel(item.id);
  const reply = await handOver({ url, fileName, referrer: item.referrer || '' });
  if (reply.ok) {
    await chrome.downloads.erase({ id: item.id });
    return;
  }

  // The app could not take it, so the browser downloads it after all. Nothing is lost.
  console.warn('AWX Downloader: handing the download back to the browser:', reply.error);
  await chrome.downloads.erase({ id: item.id });
  await chrome.downloads.download({ url });
}

// ---- 2. video and audio streams ----------------------------------------------------------

function classifyMedia(details) {
  let path;
  try {
    const address = new URL(details.url);
    // YouTube's video servers: pieces of protected playback, never a downloadable file. This also
    // keeps YouTube players embedded in other sites out of the list.
    if (/(^|\.)googlevideo\.com$/.test(address.hostname)) return null;
    path = address.pathname;
  } catch {
    return null;
  }
  const extension = extensionOf(path);
  const header = (name) =>
    details.responseHeaders?.find((h) => h.name.toLowerCase() === name)?.value?.toLowerCase() ?? '';
  const type = header('content-type');

  if (type.includes('mpegurl') || extension === 'm3u8') return { kind: 'hls', label: 'Video stream (HLS)' };
  if (type.includes('dash+xml') || extension === 'mpd') return { kind: 'dash', label: 'Video stream (DASH)' };

  if (FRAGMENT_EXTENSIONS.includes(extension) || type === 'video/mp2t') return null;
  if (!type.startsWith('video/') && !type.startsWith('audio/')) return null;

  // For a partial response the full size is the number after the slash in Content-Range.
  const total = Number(header('content-range').split('/')[1] || header('content-length') || 0);
  if (total > 0 && total < MIN_DIRECT_MEDIA_BYTES) return null;
  return { kind: 'file', label: type.startsWith('audio/') ? 'Audio file' : 'Video file', size: total };
}

// Storage updates are read-modify-write, so they are run one after another.
let storageQueue = Promise.resolve();
const queued = (work) => (storageQueue = storageQueue.then(work, work));

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0 || details.statusCode < 200 || details.statusCode >= 300) return;
    const media = classifyMedia(details);
    if (!media) return;

    queued(async () => {
      const key = `tab:${details.tabId}`;
      const list = (await chrome.storage.session.get(key))[key] ?? [];
      if (list.some((entry) => entry.url === details.url)) return;

      list.push({ url: details.url, ...media, name: decodeURIComponent(new URL(details.url).pathname.split('/').pop() || 'stream') });
      while (list.length > MAX_MEDIA_PER_TAB) list.shift();
      await chrome.storage.session.set({ [key]: list });
      await chrome.action.setBadgeBackgroundColor({ tabId: details.tabId, color: '#0F766E' });
      await chrome.action.setBadgeText({ tabId: details.tabId, text: String(list.length) });
    }).catch(() => {});
  },
  { urls: ['http://*/*', 'https://*/*'], types: ['media', 'xmlhttprequest', 'object', 'other'] },
  ['responseHeaders'],
);

function forgetTab(tabId) {
  queued(() => chrome.storage.session.remove(`tab:${tabId}`)).catch(() => {});
}

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (!change.url) return; // the page moved on; its streams no longer apply
  forgetTab(tabId);
  chrome.action.setBadgeText({ tabId, text: '' }).catch(() => {});
});
chrome.tabs.onRemoved.addListener(forgetTab);

// ---- 3. right-click menu -----------------------------------------------------------------

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: 'link', title: 'Download link with AWX Downloader', contexts: ['link'] });
    chrome.contextMenus.create({ id: 'media', title: 'Download this video or audio with AWX Downloader', contexts: ['video', 'audio'] });
    chrome.contextMenus.create({ id: 'allLinks', title: 'Download all links on this page with AWX Downloader', contexts: ['page'] });
    chrome.contextMenus.create({ id: 'selectedLinks', title: 'Download selected links with AWX Downloader', contexts: ['selection'] });
  });
});

// Asks the page script for its links, then hands the list to the app, which shows it for review.
async function sendLinks(info, tab, selectionOnly) {
  let links = [];
  try {
    const reply = await chrome.tabs.sendMessage(tab.id, { cmd: 'collectLinks', selectionOnly }, { frameId: info.frameId ?? 0 });
    links = reply?.links ?? [];
  } catch {
    // The page script is not there: a browser page, the web store, or a tab opened before the extension was loaded.
    await flagProblem(tab?.id, 'Links cannot be read from this page. If it was open before the extension was added, reload it.');
    return;
  }
  if (links.length === 0) {
    await flagProblem(tab?.id, selectionOnly ? 'There are no links in the selected text.' : 'There are no links on this page.');
    return;
  }
  const reply = await sendToApp({ type: 'addMany', urls: links, referrer: info.pageUrl || tab?.url || '' });
  if (!reply.ok) await flagProblem(tab?.id, reply.error);
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === 'allLinks' || info.menuItemId === 'selectedLinks') {
    if (tab?.id !== undefined) await sendLinks(info, tab, info.menuItemId === 'selectedLinks');
    return;
  }
  const url = info.menuItemId === 'link' ? info.linkUrl : info.srcUrl;
  if (!url || !/^https?:/i.test(url)) {
    await flagProblem(tab?.id, 'This item is played from inside the page and has no address to download. Open the AWX Downloader button to see streams found on this page.');
    return;
  }
  const kind = { m3u8: 'hls', mpd: 'dash' }[extensionOf(new URL(url).pathname)] ?? 'file';
  const reply = await handOver({ url, kind, referrer: info.pageUrl || '', pageTitle: tab?.title || '' });
  if (!reply.ok) await flagProblem(tab?.id, reply.error);
});

// There is no page to show an error on, so mark the toolbar button and explain in its tooltip.
async function flagProblem(tabId, message) {
  if (tabId === undefined) return;
  await chrome.action.setBadgeBackgroundColor({ tabId, color: '#B42318' });
  await chrome.action.setBadgeText({ tabId, text: '!' });
  await chrome.action.setTitle({ tabId, title: `AWX Downloader: ${message}` });
}

// ---- popup -------------------------------------------------------------------------------

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  (async () => {
    switch (message?.cmd) {
      case 'pageMedia': {
        // From the button on a page: the streams noticed in that tab.
        const key = `tab:${sender.tab?.id}`;
        return { media: (await chrome.storage.session.get(key))[key] ?? [] };
      }
      case 'state': {
        const key = `tab:${message.tabId}`;
        const [settings, stored, app] = await Promise.all([
          getSettings(),
          chrome.storage.session.get(key),
          sendToApp({ type: 'ping' }),
        ]);
        const { pageButton } = await chrome.storage.local.get({ pageButton: true });
        return { capture: settings.capture, pageButton, media: stored[key] ?? [], app };
      }
      case 'setCapture':
        await chrome.storage.local.set({ capture: Boolean(message.value) });
        return { ok: true };
      case 'setPageButton':
        await chrome.storage.local.set({ pageButton: Boolean(message.value) });
        return { ok: true };
      case 'download':
        return handOver({
          url: message.entry.url,
          kind: ['hls', 'dash'].includes(message.entry.kind) ? message.entry.kind : 'file',
          referrer: message.pageUrl || '',
          pageTitle: message.pageTitle || '',
        });
      default:
        return { ok: false, error: 'Unknown request.' };
    }
  })().then(respond, (error) => respond({ ok: false, error: String(error?.message ?? error) }));
  return true; // the answer is sent asynchronously
});
