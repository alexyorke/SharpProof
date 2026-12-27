import { readFileSync } from "node:fs";

// A raw CDN failure can persist across retries. Ask GitHub for metadata
// at the same immutable revision and require the exact file and download URL.
const pinned = /^https:\/\/raw\.githubusercontent\.com\/([\w.-]+)\/([\w.-]+)\/([a-f0-9]{40})\/([\w./-]+)$/;
const urls = readFileSync(process.argv[2], "utf8").split("\n").filter(Boolean);
for (const url of urls) {
  const match = pinned.exec(url);
  if (match) {
    const [, owner, repo, commit, path] = match;
    const segments = [owner, repo, ...path.split("/")];
    if (segments.every(segment => segment && segment !== "." && segment !== "..")) {
      const api = `https://api.github.com/repos/${owner}/${repo}/contents/${path}?ref=${commit}`;
      try {
        const result = await fetch(api, { redirect: "error", signal: AbortSignal.timeout(10000) });
        if (result.ok) {
          const file = await result.json();
          if (file.type === "file" && file.path === path && file.download_url === url) {
            console.error(`Verified pinned file through the GitHub contents API: ${url}`);
            continue;
          }
        }
      } catch {
        // Keep the original URL in the retry set if metadata is unavailable.
      }
    }
  }
  console.log(url);
}
