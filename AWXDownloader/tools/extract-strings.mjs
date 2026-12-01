// Collects every phrase the app can show, and writes the English language file that translators
// copy and fill in:  src/AWXDownloader.App/Languages/en.json
//
//   node tools/extract-strings.mjs
//
// Run it after changing any text in the app. The tests then say which translations are missing.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const appDir = path.join(root, 'src', 'AWXDownloader.App');
const keys = new Set();
const tidy = (text) => text.split(/\s+/).filter(Boolean).join(' ');
const add = (text) => {
  const key = tidy(text);
  if (/\p{L}/u.test(key)) keys.add(key);
};
const decodeXml = (text) =>
  text
    .replace(/&#x([0-9A-Fa-f]+);/g, (m, hex) => String.fromCodePoint(parseInt(hex, 16)))
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&');

// ---- text written in the screens (XAML) ----
for (const file of fs.readdirSync(appDir).filter((f) => f.endsWith('.xaml'))) {
  const xaml = fs.readFileSync(path.join(appDir, file), 'utf8');
  for (const match of xaml.matchAll(/\b(?:Title|Text|Content|Header|ToolTip|AutomationProperties\.Name)="([^"{][^"]*)"/g)) add(decodeXml(match[1]));
  // text written between tags: <TextBlock>some <Run>mixed</Run> text</TextBlock>
  for (const block of xaml.matchAll(/<TextBlock\b[^>]*[^/]>([\s\S]*?)<\/TextBlock>/g))
    for (const piece of block[1].split(/<[^>]+>/)) add(decodeXml(piece));
}

// ---- text produced by code: L.T("...") and L.F("...", values) ----
const escapes = { '"': '"', '\\': '\\', n: '\n', r: '\r', t: '\t' };
const unescape = (text) => text.replace(/\\(["\\nrt])/g, (m, c) => escapes[c]);
for (const file of fs.readdirSync(appDir).filter((f) => f.endsWith('.cs')))
  for (const match of fs.readFileSync(path.join(appDir, file), 'utf8').matchAll(/\bL\.(?:T|F)\(\s*"((?:[^"\\]|\\.)*)"/g)) add(unescape(match[1]));

// ---- phrases that come from the download engine and are shown as they are ----
// (Engine messages that contain a changing value, such as a server's error code, stay in English.)
const fromEngine = [
  'General', 'Compressed', 'Documents', 'Music', 'Programs', 'Video',
  'MP4 video (H.264 and AAC, plays almost everywhere)', 'MP4 without re-encoding (fast, same quality)', 'MP3 audio only', 'M4A audio only (AAC)',
  'unknown error',
  'Enter a web address that starts with http:// or https://.',
  'The file changed on the server, so the download started again.',
  'The server stopped responding.',
  'The server kept closing the connection.',
  'The download ended before every part was fetched.',
  'The connection closed before the whole file arrived.',
  'This stream is copy-protected (DRM) and cannot be downloaded.',
  'Live streams are not supported; only finished recordings can be downloaded.',
  'This address is not a video stream (an HLS or DASH playlist).',
  'The playlist does not list any media segments.',
  'The manifest does not list any video or audio.',
  'This stream keeps its sound in a separate track, and joining them needs ffmpeg. The file has no sound.',
  'This stream is in several sections; only the first was downloaded.',
  'Joining picture and sound…',
  'Saved as .ts because it could not be repackaged as MP4.',
  'This needs ffmpeg, which was not found. Install it (for example: winget install Gyan.FFmpeg) or set its location in Settings.',
  'The file to convert has been moved or deleted.',
  'That address could not be read as a web page.',
  'Choose at least one file type to look for.',
  'Choose the folder to save the copy into.',
  'Pause the download before changing its address.',
  'This download has already finished.',
  'That download is no longer in the list.',
  'Windows Defender reported a threat in this file. Do not open it.',
  "Windows Defender's scanner was not found on this PC.",
  'The virus scanner set in Settings was not found.',
  'The file was no longer there to be checked. Your antivirus may already have removed it.',
  'The virus scan took too long and was stopped.',
  'The virus scanner could not be started.',
];
fromEngine.forEach(add);

const sorted = [...keys].sort((a, b) => a.localeCompare(b, 'en'));
const out = path.join(appDir, 'Languages', 'en.json');
fs.mkdirSync(path.dirname(out), { recursive: true });
fs.writeFileSync(out, JSON.stringify({ name: 'English', strings: Object.fromEntries(sorted.map((k) => [k, k])) }, null, 2) + '\n');
console.log(`${sorted.length} phrases written to ${path.relative(root, out)}`);
