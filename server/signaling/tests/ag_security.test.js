import test from 'node:test';
import assert from 'node:assert/strict';
import {
  extractClientIp,
  isBlockedBridgePath,
  isValidBridgeId,
  normalizeApiPath,
  PairRateLimiter,
  sanitizeForwardHeaders,
  sanitizeResponseHeaders,
  verifySecret,
} from '../src/ag_relay/security.js';

test('verifySecret validates constant-time equality and rejects empties', () => {
  assert.equal(verifySecret('secret-abc-123', 'secret-abc-123'), true);
  assert.equal(verifySecret('secret-abc-124', 'secret-abc-123'), false);
  assert.equal(verifySecret('short', 'secret-abc-123'), false);
  assert.equal(verifySecret('', ''), false);
  assert.equal(verifySecret('', 'expected'), false);
  assert.equal(verifySecret('provided', ''), false);
  assert.equal(verifySecret(null, 'expected'), false);
});

test('isValidBridgeId accepts safe identifiers and rejects traversal/symbols', () => {
  assert.equal(isValidBridgeId('default'), true);
  assert.equal(isValidBridgeId('pc-kantor_01'), true);
  assert.equal(isValidBridgeId(''), false);
  assert.equal(isValidBridgeId('../admin'), false);
  assert.equal(isValidBridgeId('pc/2'), false);
  assert.equal(isValidBridgeId('pc?id=1'), false);
  assert.equal(isValidBridgeId('a'.repeat(65)), false);
});

test('normalizeApiPath and isBlockedBridgePath block localhost PIN/console endpoints and traversals', () => {
  assert.equal(normalizeApiPath('status'), '/api/v1/status');
  assert.equal(normalizeApiPath('/prompt/'), '/api/v1/prompt');
  assert.equal(normalizeApiPath('auth/../auth/pin'), '/api/v1/auth/pin');
  assert.equal(normalizeApiPath('system/console/toggle/'), '/api/v1/system/console/toggle');

  assert.equal(isBlockedBridgePath(normalizeApiPath('auth/pin')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('auth/pin/refresh')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('auth/pin/set')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('auth/../auth/pin')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('AUTH/PIN')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('system/console/toggle')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('../../etc/passwd')), true);
  assert.equal(isBlockedBridgePath(normalizeApiPath('')), true);

  assert.equal(isBlockedBridgePath(normalizeApiPath('auth/pair')), false);
  assert.equal(isBlockedBridgePath(normalizeApiPath('prompt')), false);
  assert.equal(isBlockedBridgePath(normalizeApiPath('upload')), false);
  assert.equal(isBlockedBridgePath(normalizeApiPath('status')), false);
});

test('sanitizeForwardHeaders and sanitizeResponseHeaders strip hop-by-hop and relay secrets', () => {
  const fwd = sanitizeForwardHeaders({
    Host: 'remote.agoy507.my.id',
    Authorization: 'Bearer tok-1',
    Connection: 'keep-alive',
    'Content-Length': '120',
    'X-Ag-Bridge-Secret': 'top-secret',
    'X-Relay-Key': 'relay-key',
    'Proxy-Authorization': 'Basic xxx',
    'Content-Type': 'application/json',
  });

  assert.equal(fwd.host, undefined);
  assert.equal(fwd.connection, undefined);
  assert.equal(fwd['content-length'], undefined);
  assert.equal(fwd['x-ag-bridge-secret'], undefined);
  assert.equal(fwd['x-relay-key'], undefined);
  assert.equal(fwd['proxy-authorization'], undefined);
  assert.equal(fwd.authorization, 'Bearer tok-1');
  assert.equal(fwd['content-type'], 'application/json');
  assert.equal(fwd['x-forwarded-via'], 'antigravity-relay');

  const resp = sanitizeResponseHeaders({
    Connection: 'close',
    'Transfer-Encoding': 'chunked',
    'Content-Length': '55',
    'Content-Type': 'application/json',
    'X-Custom-Bridge': 'ok',
  });
  assert.equal(resp.connection, undefined);
  assert.equal(resp['transfer-encoding'], undefined);
  assert.equal(resp['content-length'], undefined);
  assert.equal(resp['content-type'], 'application/json');
  assert.equal(resp['x-custom-bridge'], 'ok');
});

test('extractClientIp prefers Cloudflare header, then XFF, then socket', () => {
  assert.equal(
    extractClientIp({
      headers: {
        'cf-connecting-ip': '198.51.100.10',
        'x-forwarded-for': '203.0.113.1, 10.0.0.1',
      },
      socket: { remoteAddress: '127.0.0.1' },
    }),
    '198.51.100.10',
  );
  assert.equal(
    extractClientIp({
      headers: { 'x-forwarded-for': '203.0.113.5, 172.18.0.2' },
      socket: { remoteAddress: '127.0.0.1' },
    }),
    '203.0.113.5',
  );
  assert.equal(
    extractClientIp({ headers: {}, socket: { remoteAddress: '127.0.0.9' } }),
    '127.0.0.9',
  );
});

test('PairRateLimiter locks after maxFailures and clears on expiry or success', () => {
  const limiter = new PairRateLimiter({
    maxFailures: 3,
    windowMs: 60_000,
    lockoutMs: 120_000,
  });

  const t0 = 1_000_000;
  assert.equal(limiter.checkLockedSeconds('1.2.3.4', t0), 0);
  assert.equal(limiter.recordFailure('1.2.3.4', t0), 0);
  assert.equal(limiter.recordFailure('1.2.3.4', t0 + 1000), 0);
  const lockSecs = limiter.recordFailure('1.2.3.4', t0 + 2000);
  assert.equal(lockSecs, 120);
  assert.equal(limiter.checkLockedSeconds('1.2.3.4', t0 + 30_000) > 0, true);

  // Separate IP unaffected
  assert.equal(limiter.checkLockedSeconds('5.6.7.8', t0 + 30_000), 0);

  // Expires after lockout
  assert.equal(limiter.checkLockedSeconds('1.2.3.4', t0 + 2000 + 120_001), 0);

  // Success clears failures
  limiter.recordFailure('9.9.9.9', t0);
  limiter.recordFailure('9.9.9.9', t0 + 100);
  limiter.recordSuccess('9.9.9.9');
  assert.equal(limiter.recordFailure('9.9.9.9', t0 + 200), 0);
});
