// Static server + /api proxy for the NON-PRODUCTION release. No dependencies (Node 22 built-ins only).
// Serves ./site, falls back to index.html for application routes, and forwards /api, /health to the local API only.
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'site');
const port = Number(process.env.WEB_PORT || 4400);
const apiPort = Number(process.env.API_PORT || 5480);
const types = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.css': 'text/css', '.json': 'application/json',
  '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon', '.woff2': 'font/woff2', '.txt': 'text/plain; charset=utf-8' };

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://localhost');
  if (url.pathname.startsWith('/api') || url.pathname.startsWith('/health')) {
    const p = http.request({ host: '127.0.0.1', port: apiPort, path: req.url, method: req.method, headers: { ...req.headers, host: `localhost:${apiPort}` } },
      (r) => { res.writeHead(r.statusCode || 502, r.headers); r.pipe(res); });
    p.on('error', () => { res.writeHead(502); res.end('API unavailable'); });
    req.pipe(p);
    return;
  }
  let rel;
  try { rel = decodeURIComponent(url.pathname); } catch { res.writeHead(400); res.end(); return; }
  let file = path.resolve(root, '.' + path.sep + rel.replace(/^[/\\]+/, ''));
  if (file !== root && !file.startsWith(root + path.sep)) { res.writeHead(403); res.end(); return; }   // path traversal
  if (!fs.existsSync(file) || fs.statSync(file).isDirectory()) file = path.join(root, 'index.html');
  res.writeHead(200, { 'Content-Type': types[path.extname(file)] || 'application/octet-stream', 'X-Content-Type-Options': 'nosniff', 'Referrer-Policy': 'no-referrer' });
  fs.createReadStream(file).pipe(res);
}).listen(port, '127.0.0.1', () => console.log(`web on http://localhost:${port} (api ${apiPort})`));
