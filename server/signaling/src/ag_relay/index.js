import express from 'express';
import { WebSocketServer } from 'ws';
import {
  extractClientIp,
  isBlockedBridgePath,
  isValidBridgeId,
  normalizeApiPath,
  PairRateLimiter,
  sanitizeForwardHeaders,
  sanitizeResponseHeaders,
  verifySecret,
} from './security.js';
import {
  BridgeOfflineError,
  RelayManager,
  TunnelTimeoutError,
} from './relay_manager.js';

function rejectHttpUpgrade(socket, statusCode, statusText, message) {
  const payload = JSON.stringify({ error: message });
  const raw = [
    `HTTP/1.1 ${statusCode} ${statusText}`,
    'Content-Type: application/json; charset=utf-8',
    `Content-Length: ${Buffer.byteLength(payload, 'utf8')}`,
    'Connection: close',
    '',
    payload,
  ].join('\r\n');
  try {
    socket.write(raw);
  } finally {
    socket.destroy();
  }
}

function extractBearerToken(authHeader) {
  if (typeof authHeader !== 'string') {
    return '';
  }
  const match = authHeader.trim().match(/^Bearer\s+(\S+)$/i);
  return match ? match[1] : '';
}

function getRawQueryString(req) {
  const target = req?.originalUrl || req?.url || '';
  const qIdx = target.indexOf('?');
  return qIdx >= 0 ? target.slice(qIdx + 1) : '';
}

export function createAntigravityRelay(config = {}) {
  const bridgeSecret = String(
    config.bridgeSecret ?? process.env.AG_BRIDGE_SECRET ?? '',
  );
  const relayKey = String(config.relayKey ?? process.env.AG_RELAY_KEY ?? '');
  const defaultBridgeId = String(
    config.defaultBridgeId ?? process.env.AG_DEFAULT_BRIDGE_ID ?? 'default',
  );
  const maxBodyBytes = Number(
    config.maxBodyBytes ?? process.env.AG_MAX_BODY_BYTES ?? 30 * 1024 * 1024,
  );
  const httpTimeoutMs = Number(
    config.httpTimeoutMs ?? process.env.AG_HTTP_TIMEOUT_MS ?? 65_000,
  );
  const pairMaxFailures = Number(
    config.pairMaxFailures ?? process.env.AG_PAIR_MAX_FAILURES ?? 5,
  );
  const pairWindowMs = Number(
    config.pairWindowMs ?? process.env.AG_PAIR_WINDOW_MS ?? 300_000,
  );
  const pairLockoutMs = Number(
    config.pairLockoutMs ?? process.env.AG_PAIR_LOCKOUT_MS ?? 900_000,
  );

  const startedAt = Date.now();
  const manager = new RelayManager();
  const rateLimiter = new PairRateLimiter({
    maxFailures: pairMaxFailures,
    windowMs: pairWindowMs,
    lockoutMs: pairLockoutMs,
  });

  const tunnelWss = new WebSocketServer({
    noServer: true,
    maxPayload: Math.ceil(maxBodyBytes * 1.5) + 1024 * 1024,
  });
  const mobileWss = new WebSocketServer({
    noServer: true,
    maxPayload: 1024 * 1024,
  });

  const router = express.Router();

  // CORS for mobile/web callers accessing /ag/*
  router.use((req, res, next) => {
    res.setHeader('Access-Control-Allow-Origin', '*');
    res.setHeader(
      'Access-Control-Allow-Methods',
      'GET, POST, PUT, PATCH, DELETE, OPTIONS',
    );
    res.setHeader(
      'Access-Control-Allow-Headers',
      'Authorization, Content-Type, X-Relay-Key, X-Ag-Bridge-Secret',
    );
    if (req.method === 'OPTIONS') {
      res.status(204).end();
      return;
    }
    next();
  });

  function getStats() {
    return {
      enabled: Boolean(bridgeSecret),
      bridgesOnline: manager.listBridges().length,
    };
  }

  router.get('/health', (_req, res) => {
    const stats = getStats();
    res.json({
      status: 'ok',
      service: 'antigravity-relay',
      enabled: stats.enabled,
      bridgesOnline: stats.bridgesOnline,
      uptimeSeconds: Math.floor((Date.now() - startedAt) / 1000),
    });
  });

  router.get('/status', (req, res) => {
    const providedBridgeSecret = String(
      req.headers['x-ag-bridge-secret'] || '',
    );
    const providedRelayKey = String(req.headers['x-relay-key'] || '');

    const authorizedByBridge = verifySecret(providedBridgeSecret, bridgeSecret);
    const authorizedByRelay =
      Boolean(relayKey) && verifySecret(providedRelayKey, relayKey);

    if (!authorizedByBridge && !authorizedByRelay) {
      res.status(401).json({ detail: 'Unauthorized relay status access' });
      return;
    }

    res.json({
      success: true,
      enabled: Boolean(bridgeSecret),
      bridges: manager.listBridges(),
      uptimeSeconds: Math.floor((Date.now() - startedAt) / 1000),
    });
  });

  const rawBodyParser = express.raw({
    type: () => true,
    limit: maxBodyBytes,
  });

  async function proxyHttpRequest(req, res, bridgeId, subPath) {
    if (!bridgeSecret) {
      res.status(503).json({
        detail: 'Antigravity relay is disabled (AG_BRIDGE_SECRET not configured)',
      });
      return;
    }

    if (!isValidBridgeId(bridgeId)) {
      res.status(400).json({ detail: 'Invalid bridge ID' });
      return;
    }

    if (relayKey) {
      const providedKey = String(req.headers['x-relay-key'] || '');
      if (!verifySecret(providedKey, relayKey)) {
        res.status(401).json({ detail: 'Missing or invalid X-Relay-Key' });
        return;
      }
    }

    const apiPath = normalizeApiPath(subPath);
    if (isBlockedBridgePath(apiPath)) {
      res.status(403).json({ detail: 'Endpoint blocked on public relay' });
      return;
    }

    const method = req.method.toUpperCase();
    const isPairEndpoint = method === 'POST' && apiPath === '/api/v1/auth/pair';
    const clientIp = extractClientIp(req);

    if (isPairEndpoint) {
      const lockedSeconds = rateLimiter.checkLockedSeconds(clientIp);
      if (lockedSeconds > 0) {
        res.setHeader('Retry-After', String(lockedSeconds));
        res.status(429).json({
          detail: `Terlalu banyak percobaan PIN gagal. Coba lagi dalam ${lockedSeconds} detik.`,
        });
        return;
      }
    } else if (!extractBearerToken(req.headers.authorization)) {
      res.status(401).json({ detail: 'Missing or invalid Bearer token' });
      return;
    }

    const bodyBuffer = Buffer.isBuffer(req.body) ? req.body : Buffer.alloc(0);
    const query = getRawQueryString(req);
    const forwardHeaders = sanitizeForwardHeaders(req.headers);

    try {
      const bridged = await manager.forwardHttpRequest(bridgeId, {
        method,
        path: apiPath,
        query,
        headers: forwardHeaders,
        bodyBuffer,
        timeoutMs: httpTimeoutMs,
      });

      if (isPairEndpoint) {
        if (bridged.statusCode === 200) {
          rateLimiter.recordSuccess(clientIp);
        } else if (bridged.statusCode === 401 || bridged.statusCode === 403) {
          rateLimiter.recordFailure(clientIp);
        }
      }

      const safeRespHeaders = sanitizeResponseHeaders(bridged.headers);
      for (const [k, v] of Object.entries(safeRespHeaders)) {
        res.setHeader(k, v);
      }
      res.status(bridged.statusCode).send(bridged.body);
    } catch (err) {
      if (err instanceof BridgeOfflineError || err instanceof TunnelTimeoutError) {
        res.status(err.statusCode).json({ detail: err.message });
        return;
      }
      res.status(500).json({ detail: 'Internal relay error' });
    }
  }

  function handlePayloadTooLarge(err, _req, res, next) {
    if (err && (err.type === 'entity.too.large' || err.status === 413)) {
      res.status(413).json({
        detail: `Payload terlalu besar (maksimal ${maxBodyBytes} bytes)`,
      });
      return;
    }
    next(err);
  }

  router.all(
    '/b/:bridgeId/api/v1/*',
    rawBodyParser,
    handlePayloadTooLarge,
    (req, res) => proxyHttpRequest(req, res, req.params.bridgeId, req.params[0]),
  );

  router.all(
    '/api/v1/*',
    rawBodyParser,
    handlePayloadTooLarge,
    (req, res) => proxyHttpRequest(req, res, defaultBridgeId, req.params[0]),
  );

  function handleTunnelUpgrade(req, socket, head) {
    if (!bridgeSecret) {
      rejectHttpUpgrade(
        socket,
        503,
        'Service Unavailable',
        'Antigravity relay disabled',
      );
      return;
    }

    const headerSecret =
      String(req.headers['x-ag-bridge-secret'] || '') ||
      extractBearerToken(req.headers.authorization);
    if (!verifySecret(headerSecret, bridgeSecret)) {
      rejectHttpUpgrade(socket, 401, 'Unauthorized', 'Invalid bridge secret');
      return;
    }

    const reqUrl = new URL(req.url || '/ag/tunnel', 'http://localhost');
    const bridgeId = reqUrl.searchParams.get('bridge_id') || defaultBridgeId;
    if (!isValidBridgeId(bridgeId)) {
      rejectHttpUpgrade(socket, 400, 'Bad Request', 'Invalid bridge_id');
      return;
    }

    tunnelWss.handleUpgrade(req, socket, head, (ws) => {
      const conn = manager.registerBridge(bridgeId, ws);
      ws.on('message', (data) => manager.handleBridgeFrame(conn, data));
      ws.on('close', () => manager.unregisterBridge(bridgeId, ws));
      ws.on('error', () => manager.unregisterBridge(bridgeId, ws));
    });
  }

  function handleMobileWsUpgrade(req, socket, head, bridgeIdOverride = null) {
    if (!bridgeSecret) {
      rejectHttpUpgrade(
        socket,
        503,
        'Service Unavailable',
        'Antigravity relay disabled',
      );
      return;
    }

    const bridgeId = bridgeIdOverride || defaultBridgeId;
    if (!isValidBridgeId(bridgeId)) {
      rejectHttpUpgrade(socket, 400, 'Bad Request', 'Invalid bridge ID');
      return;
    }

    const reqUrl = new URL(req.url || '/ag/ws/events', 'http://localhost');
    if (relayKey) {
      const providedKey =
        String(req.headers['x-relay-key'] || '') ||
        (reqUrl.searchParams.get('relay_key') || '');
      if (!verifySecret(providedKey, relayKey)) {
        rejectHttpUpgrade(socket, 401, 'Unauthorized', 'Invalid relay key');
        return;
      }
    }

    const token = reqUrl.searchParams.get('token') || '';
    if (!token.trim()) {
      rejectHttpUpgrade(socket, 401, 'Unauthorized', 'Missing token');
      return;
    }

    if (!manager.isBridgeOnline(bridgeId)) {
      rejectHttpUpgrade(socket, 503, 'Service Unavailable', 'PC Bridge offline');
      return;
    }

    reqUrl.searchParams.delete('relay_key');
    const forwardedQuery = reqUrl.searchParams.toString();

    mobileWss.handleUpgrade(req, socket, head, (ws) => {
      let sessionId;
      try {
        sessionId = manager.openMobileWs(bridgeId, ws, {
          path: '/ws/events',
          query: forwardedQuery,
        });
      } catch {
        ws.close(1013, 'PC Bridge offline');
        return;
      }

      ws.on('message', (data) => {
        manager.forwardMobileWsMessage(bridgeId, sessionId, data);
      });
      ws.on('close', (code) => {
        manager.closeMobileWs(bridgeId, sessionId, code);
      });
      ws.on('error', () => {
        manager.closeMobileWs(bridgeId, sessionId, 1011);
      });
    });
  }

  function heartbeatSweep() {
    manager.heartbeatSweep();
  }

  function shutdown() {
    manager.closeAll();
    tunnelWss.close();
    mobileWss.close();
  }

  return {
    router,
    handleTunnelUpgrade,
    handleMobileWsUpgrade,
    getStats,
    heartbeatSweep,
    shutdown,
  };
}
