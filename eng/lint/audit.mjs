import fs from 'node:fs';
import zlib from 'node:zlib';

const lockfilePath = process.argv[2] ?? '/opt/sharpproof/lint/package-lock.json';
const endpoint = 'https://registry.npmjs.org/-/npm/v1/security/advisories/bulk';

const raw = fs.readFileSync(lockfilePath, 'utf8');
const lockfile = JSON.parse(raw);
if (!lockfile || typeof lockfile.packages !== 'object' || lockfile.packages === null) {
  throw new Error(`Lockfile does not contain a packages map: ${lockfilePath}`);
}

const packageVersions = new Map();
for (const [entryKey, entry] of Object.entries(lockfile.packages)) {
  if (!entryKey || !entry || entry.dev === true || entry.link === true || typeof entry.version !== 'string' || entry.version.length === 0) {
    continue;
  }
  const marker = 'node_modules/';
  const markerIndex = entryKey.lastIndexOf(marker);
  const name = typeof entry.name === 'string' && entry.name.length > 0
    ? entry.name
    : (markerIndex >= 0 ? entryKey.slice(markerIndex + marker.length) : entryKey);
  if (!packageVersions.has(name)) {
    packageVersions.set(name, new Set());
  }
  packageVersions.get(name).add(entry.version);
}

if (packageVersions.size === 0) {
  throw new Error(`No non-dev packages found in lockfile: ${lockfilePath}`);
}

const payload = Object.fromEntries(
  Array.from(packageVersions.entries())
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([name, versions]) => [name, Array.from(versions).sort()])
);
const body = zlib.gzipSync(Buffer.from(JSON.stringify(payload), 'utf8'));

let responseData = null;
let lastError = null;
for (let attempt = 1; attempt <= 3; attempt++) {
  try {
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: {
        'Accept': 'application/json',
        'Content-Type': 'application/json',
        'Content-Encoding': 'gzip',
      },
      body,
      signal: AbortSignal.timeout(30_000),
    });
    if (!response.ok) {
      const errorBody = await response.text();
      throw new Error(`npm advisory API returned HTTP ${response.status}: ${errorBody.slice(0, 300)}`);
    }
    responseData = await response.json();
    lastError = null;
    break;
  } catch (error) {
    lastError = error;
    if (attempt < 3) {
      await new Promise((resolve) => setTimeout(resolve, attempt * 1000));
    }
  }
}

if (lastError !== null || responseData === null || typeof responseData !== 'object' || Array.isArray(responseData)) {
  throw lastError ?? new Error('npm advisory API returned an unexpected payload.');
}

const advisories = [];
for (const [packageName, entries] of Object.entries(responseData)) {
  if (!Array.isArray(entries)) {
    throw new Error(`Unexpected advisory entry list for package ${packageName}.`);
  }
  for (const item of entries) {
    const url = typeof item?.url === 'string' ? item.url : '';
    const match = url.match(/\/advisories\/(GHSA-[a-z0-9-]+)$/);
    if (!match) {
      throw new Error(`Unrecognized advisory URL for ${packageName}: ${url}`);
    }
    advisories.push({
      advisory: match[1],
      package: packageName,
      severity: typeof item.severity === 'string' ? item.severity : 'unknown',
      url,
    });
  }
}

advisories.sort((a, b) => `${a.advisory}|${a.package}`.localeCompare(`${b.advisory}|${b.package}`));
process.stdout.write(`${JSON.stringify({ packageCount: packageVersions.size, advisories })}\n`);
