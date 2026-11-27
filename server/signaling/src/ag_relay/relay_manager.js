import crypto from 'node:crypto';
import { WebSocket } from 'ws';

export class BridgeOfflineError extends Error {
  constructor(message = 'PC Bridge sedang offline atau belum terhubung ke relay.') {
    super(message);
    this.name = 'BridgeOfflineError';
    this.statusCode = 502;
  }
}

export class TunnelTimeoutError extends Error {
  constructor(message = 'Waktu tunggu respons dari PC Bridge habis.') {
    super(message);
    this.name = 'TunnelTimeoutError';
    this.statusCode = 504;
  }
}

function sanitizeWsCloseCode(code) {
  const numeric = Number(code);
  if (numeric === 1000 || (numeric >= 3000 && numeric <= 4999)) {
    return numeric;
  }
  return 1000;
}

/** Manages outbound PC Bridge WebSocket tunnels, HTTP request multiplexing, and mobile WS sessions. */
export class RelayManager {
  constructor() {
    this.bridges = new Map();
  }

  _sendBridgeJson(conn, payload) {
    if (!conn || conn.ws.readyState !== WebSocket.OPEN) {
      return false;
    }
    conn.ws.send(JSON.stringify(payload));
    return true;
  }

  _teardownBridgeState(conn, closeReason = 'PC Bridge offline') {
    for (const [reqId, pending] of conn.pendingRequests.entries()) {
      clearTimeout(pending.timer);
      pending.reject(new BridgeOfflineError(closeReason));
      conn.pendingRequests.delete(reqId);
    }

    for (const [sessionId, mobileWs] of conn.mobileSessions.entries()) {
      conn.mobileSessions.delete(sessionId);
      try {
        if (
          mobileWs.readyState === WebSocket.OPEN ||
          mobileWs.readyState === WebSocket.CONNECTING
        ) {
          mobileWs.close(1013, closeReason.slice(0, 100));
        }
      } catch {
        // Ignore already-closed mobile sockets
      }
    }
  }

  registerBridge(bridgeId, ws) {
    const existing = this.bridges.get(bridgeId);
    if (existing && existing.ws !== ws) {
      this._teardownBridgeState(existing, 'Bridge reconnecting');
      this.bridges.delete(bridgeId);
      try {
        if (
          existing.ws.readyState === WebSocket.OPEN ||
          existing.ws.readyState === WebSocket.CONNECTING
        ) {
          existing.ws.close(4002, 'Replaced by new bridge connection');
        }
      } catch {
        // Ignore stale socket close errors
      }
    }

    const now = Date.now();
    const conn = {
      bridgeId,
      ws,
      connectedAt: now,
      lastSeen: now,
      isAlive: true,
      pendingRequests: new Map(),
      mobileSessions: new Map(),
    };

    ws.on('pong', () => {
      conn.isAlive = true;
      conn.lastSeen = Date.now();
    });

    this.bridges.set(bridgeId, conn);
    return conn;
  }

  unregisterBridge(bridgeId, ws) {
    const current = this.bridges.get(bridgeId);
    if (!current || current.ws !== ws) {
      return;
    }
    this.bridges.delete(bridgeId);
    this._teardownBridgeState(current, 'PC Bridge offline');
  }

  isBridgeOnline(bridgeId) {
    const conn = this.bridges.get(bridgeId);
    return Boolean(conn && conn.ws.readyState === WebSocket.OPEN);
  }

  listBridges() {
    const list = [];
    for (const conn of this.bridges.values()) {
      if (conn.ws.readyState !== WebSocket.OPEN) {
        continue;
      }
      list.push({
        bridgeId: conn.bridgeId,
        connectedAt: conn.connectedAt,
        lastSeen: conn.lastSeen,
        pendingRequests: conn.pendingRequests.size,
        mobileSessions: conn.mobileSessions.size,
      });
    }
    return list;
  }

  handleBridgeFrame(conn, rawData) {
    let msg;
    try {
      const text = Buffer.isBuffer(rawData) ? rawData.toString('utf8') : String(rawData);
      msg = JSON.parse(text);
    } catch {
      console.warn(`[AG Relay] Ignored malformed frame from bridge '${conn.bridgeId}'`);
      return;
    }

    if (!msg || typeof msg !== 'object') {
      return;
    }

    conn.lastSeen = Date.now();
    conn.isAlive = true;
    const type = String(msg.type || '');

    if (type === 'ping') {
      this._sendBridgeJson(conn, { type: 'pong', ts: msg.ts || Date.now() });
      return;
    }

    if (type === 'pong' || type === 'ws_opened') {
      return;
    }

    if (type === 'http_response') {
      const requestId = String(msg.request_id || '');
      const pending = conn.pendingRequests.get(requestId);
      if (!pending) {
        return;
      }
      conn.pendingRequests.delete(requestId);
      clearTimeout(pending.timer);
      const body = msg.body_b64 ? Buffer.from(String(msg.body_b64), 'base64') : Buffer.alloc(0);
      pending.resolve({
        statusCode: Number(msg.status_code || 200),
        headers: msg.headers && typeof msg.headers === 'object' ? msg.headers : {},
        body,
      });
      return;
    }

    if (type === 'ws_message') {
      const sessionId = String(msg.session_id || '');
      const mobileWs = conn.mobileSessions.get(sessionId);
      if (mobileWs && mobileWs.readyState === WebSocket.OPEN) {
        mobileWs.send(String(msg.data ?? ''));
      }
      return;
    }

    if (type === 'ws_close') {
      const sessionId = String(msg.session_id || '');
      const mobileWs = conn.mobileSessions.get(sessionId);
      if (!mobileWs) {
        return;
      }
      conn.mobileSessions.delete(sessionId);
      try {
        if (
          mobileWs.readyState === WebSocket.OPEN ||
          mobileWs.readyState === WebSocket.CONNECTING
        ) {
          const safeCode = sanitizeWsCloseCode(msg.code);
          const safeReason = String(msg.reason || 'Closed by bridge').slice(0, 100);
          mobileWs.close(safeCode, safeReason);
        }
      } catch {
        // Ignore already-closed socket
      }
    }
  }

  forwardHttpRequest(
    bridgeId,
    { method, path, query = '', headers = {}, bodyBuffer = Buffer.alloc(0), timeoutMs = 65_000 },
  ) {
    const conn = this.bridges.get(bridgeId);
    if (!conn || conn.ws.readyState !== WebSocket.OPEN) {
      return Promise.reject(new BridgeOfflineError());
    }

    const requestId = crypto.randomUUID();

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        if (conn.pendingRequests.delete(requestId)) {
          reject(new TunnelTimeoutError());
        }
      }, timeoutMs);

      conn.pendingRequests.set(requestId, { resolve, reject, timer });

      const sent = this._sendBridgeJson(conn, {
        type: 'http_request',
        request_id: requestId,
        method: String(method || 'GET').toUpperCase(),
        path,
        query,
        headers,
        body_b64: Buffer.isBuffer(bodyBuffer)
          ? bodyBuffer.toString('base64')
          : Buffer.from(bodyBuffer || '').toString('base64'),
      });

      if (!sent) {
        clearTimeout(timer);
        conn.pendingRequests.delete(requestId);
        reject(new BridgeOfflineError());
      }
    });
  }

  openMobileWs(bridgeId, mobileWs, { path = '/ws/events', query = '' } = {}) {
    const conn = this.bridges.get(bridgeId);
    if (!conn || conn.ws.readyState !== WebSocket.OPEN) {
      throw new BridgeOfflineError();
    }
    const sessionId = crypto.randomUUID();
    conn.mobileSessions.set(sessionId, mobileWs);

    const sent = this._sendBridgeJson(conn, {
      type: 'ws_open',
      session_id: sessionId,
      path,
      query,
    });
    if (!sent) {
      conn.mobileSessions.delete(sessionId);
      throw new BridgeOfflineError();
    }
    return sessionId;
  }

  forwardMobileWsMessage(bridgeId, sessionId, data) {
    const conn = this.bridges.get(bridgeId);
    if (!conn || conn.ws.readyState !== WebSocket.OPEN) {
      return false;
    }
    const text = Buffer.isBuffer(data) ? data.toString('utf8') : String(data);
    return this._sendBridgeJson(conn, {
      type: 'ws_message',
      session_id: sessionId,
      data: text,
    });
  }

  closeMobileWs(bridgeId, sessionId, code = 1000) {
    const conn = this.bridges.get(bridgeId);
    if (!conn) {
      return;
    }
    conn.mobileSessions.delete(sessionId);
    if (conn.ws.readyState === WebSocket.OPEN) {
      this._sendBridgeJson(conn, {
        type: 'ws_close',
        session_id: sessionId,
        code: sanitizeWsCloseCode(code),
      });
    }
  }

  heartbeatSweep() {
    for (const [bridgeId, conn] of this.bridges.entries()) {
      if (!conn.isAlive) {
        this.bridges.delete(bridgeId);
        this._teardownBridgeState(conn, 'PC Bridge heartbeat timeout');
        try {
          conn.ws.terminate();
        } catch {
          // Ignore terminate failure
        }
        continue;
      }
      conn.isAlive = false;
      try {
        conn.ws.ping();
      } catch {
        // Ignore ping failure; next sweep handles dead socket
      }
    }
  }

  closeAll() {
    for (const [bridgeId, conn] of this.bridges.entries()) {
      this.bridges.delete(bridgeId);
      this._teardownBridgeState(conn, 'Relay server shutting down');
      try {
        if (
          conn.ws.readyState === WebSocket.OPEN ||
          conn.ws.readyState === WebSocket.CONNECTING
        ) {
          conn.ws.close(1001, 'Relay server shutting down');
        }
      } catch {
        // Ignore close failure
      }
    }
  }
}
