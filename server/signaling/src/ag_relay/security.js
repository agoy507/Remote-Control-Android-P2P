import crypto from 'node:crypto';
import path from 'node:path';

export const BRIDGE_ID_REGEX = /^[a-zA-Z0-9_-]{1,64}$/;

export const BLOCKED_BRIDGE_PATHS = new Set([
  '/api/v1/auth/pin',
  '/api/v1/auth/pin/refresh',
  '/api/v1/auth/pin/set',
  '/api/v1/system/console/toggle',
]);

const HOP_BY_HOP_REQUEST_HEADERS = new Set([
  'host',
  'connection',
  'keep-alive',
  'transfer-encoding',
  'upgrade',
  'te',
  'trailers',
  'content-length',
  'x-ag-bridge-secret',
  'x-relay-key',
]);

const HOP_BY_HOP_RESPONSE_HEADERS = new Set([
  'connection',
  'keep-alive',
  'transfer-encoding',
  'content-length',
  'upgrade',
]);

/** Constant-time string comparison using UTF-8 buffers. */
export function verifySecret(provided, expected) {
  if (typeof provided !== 'string' || typeof expected !== 'string') {
    return false;
  }
  if (!provided || !expected) {
    return false;
  }
  const providedBuf = Buffer.from(provided, 'utf8');
  const expectedBuf = Buffer.from(expected, 'utf8');
  if (providedBuf.length !== expectedBuf.length) {
    return false;
  }
  return crypto.timingSafeEqual(providedBuf, expectedBuf);
}

/** Validates bridge identifiers used in URL paths and registry keys. */
export function isValidBridgeId(id) {
  return typeof id === 'string' && BRIDGE_ID_REGEX.test(id);
}

/** Normalizes /api/v1 subpaths using POSIX normalization to catch traversal attempts. */
export function normalizeApiPath(subPath) {
  const cleanSub = String(subPath || '').split('?')[0].replace(/^\/+/, '');
  let normalized = path.posix.normalize(`/api/v1/${cleanSub}`);
  if (normalized.length > 1 && normalized.endsWith('/')) {
    normalized = normalized.slice(0, -1);
  }
  return normalized;
}

/** Returns true when the normalized path is outside /api/v1/ or points to localhost-only endpoints. */
export function isBlockedBridgePath(apiPath) {
  if (typeof apiPath !== 'string' || !apiPath.startsWith('/api/v1/')) {
    return true;
  }
  return BLOCKED_BRIDGE_PATHS.has(apiPath.toLowerCase());
}

/** Extracts client IP behind Cloudflare / Caddy proxies safely. */
export function extractClientIp(req) {
  const headers = req?.headers || {};
  const cfIp = headers['cf-connecting-ip'];
  if (typeof cfIp === 'string' && cfIp.trim()) {
    return cfIp.trim();
  }
  const xff = headers['x-forwarded-for'];
  if (typeof xff === 'string' && xff.trim()) {
    return xff.split(',')[0].trim();
  }
  return req?.socket?.remoteAddress || 'unknown';
}

/** Strips hop-by-hop headers and relay-only secrets before forwarding to PC Bridge. */
export function sanitizeForwardHeaders(headers = {}) {
  const sanitized = {};
  for (const [rawKey, rawVal] of Object.entries(headers)) {
    const key = String(rawKey).toLowerCase();
    if (HOP_BY_HOP_REQUEST_HEADERS.has(key) || key.startsWith('proxy-')) {
      continue;
    }
    if (rawVal === undefined || rawVal === null) {
      continue;
    }
    sanitized[key] = Array.isArray(rawVal) ? rawVal.join(', ') : String(rawVal);
  }
  sanitized['x-forwarded-via'] = 'antigravity-relay';
  return sanitized;
}

/** Strips hop-by-hop headers returned by PC Bridge before sending back over Express. */
export function sanitizeResponseHeaders(headers = {}) {
  const sanitized = {};
  for (const [rawKey, rawVal] of Object.entries(headers)) {
    const key = String(rawKey).toLowerCase();
    if (HOP_BY_HOP_RESPONSE_HEADERS.has(key) || key.startsWith('proxy-')) {
      continue;
    }
    if (rawVal === undefined || rawVal === null) {
      continue;
    }
    sanitized[key] = Array.isArray(rawVal) ? rawVal.join(', ') : String(rawVal);
  }
  return sanitized;
}

/** Per-IP sliding-window brute-force protector for /api/v1/auth/pair. */
export class PairRateLimiter {
  constructor({ maxFailures = 5, windowMs = 300_000, lockoutMs = 900_000 } = {}) {
    this.maxFailures = maxFailures;
    this.windowMs = windowMs;
    this.lockoutMs = lockoutMs;
    this.entries = new Map();
  }

  checkLockedSeconds(ip, now = Date.now()) {
    const entry = this.entries.get(ip);
    if (!entry || !entry.lockedUntil) {
      return 0;
    }
    if (now >= entry.lockedUntil) {
      this.entries.delete(ip);
      return 0;
    }
    return Math.ceil((entry.lockedUntil - now) / 1000);
  }

  recordFailure(ip, now = Date.now()) {
    const existing = this.entries.get(ip);
    const cutoff = now - this.windowMs;
    const recentFailures = existing
      ? existing.failures.filter((ts) => ts > cutoff)
      : [];
    const nextFailures = [...recentFailures, now];
    const lockedUntil =
      nextFailures.length >= this.maxFailures ? now + this.lockoutMs : 0;

    this.entries.set(ip, { failures: nextFailures, lockedUntil });
    return lockedUntil ? Math.ceil((lockedUntil - now) / 1000) : 0;
  }

  recordSuccess(ip) {
    this.entries.delete(ip);
  }
}
