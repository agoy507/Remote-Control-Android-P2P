# MDRemote Signaling + Antigravity Relay — Routing ikut PIN (2 Des 2026)

Perubahan dari versi sebelumnya (relay v4, 25 Nov 2026): pairing HP kini
**mengikuti PIN**, bukan lagi setting default bridge di relay.

## Yang berubah

- `signaling/src/ag_relay/index.js`
  - Pair (`POST /api/v1/auth/pair`) lewat rute default (`/ag/api/v1/*`) kini
    dicoba ke semua bridge yang online, urutan: default dulu, lalu bridge
    lain. Bridge yang PIN-nya cocok yang menjawab (200). PIN salah di semua
    bridge = 401 seperti biasa.
  - Token hasil pairing diingat relay (map token -> bridge, di memori saja):
    semua panggilan API berikutnya dengan token itu diarahkan ke bridge yang
    mengeluarkan token, walau bukan default. WS events (`/ag/ws/events`)
    juga ikut map ini.
  - Rute eksplisit `/ag/b/:bridgeId/...` tidak berubah: tetap ke bridge itu.
  - Rate limiter tidak berubah: satu request pair yang gagal = 1 kegagalan
    (5 gagal/5 mnt -> lockout 15 mnt per IP), sukses membersihkan hitungan.
- `signaling/tests/unified_server.test.js` — tes baru:
  "Pair follows the PIN across bridges and the token sticks to its bridge".
  Semua 15 tes lolos (`npm test` di PC B, 2 Des 2026).

## Catatan penting

- **`.env` TIDAK disertakan di zip ini** (berisi AG_BRIDGE_SECRET,
  SERVER_API_TOKEN, TURN_SECRET). Salin `.env` sendiri dari server lama.
  `.env.example` disertakan sebagai contoh.
- Map token -> bridge hanya di memori: **restart container signaling =
  semua HP harus pairing ulang**. Token bridge sendiri tetap berlaku 30 hari,
  tapi relay lupa pemiliknya setelah restart.
- `AG_DEFAULT_BRIDGE_ID` di `.env` tetap dipakai sebagai urutan coba pertama
  dan fallback bila token tidak dikenal.
- Kalau dua bridge memakai PIN yang sama, yang default yang menang.

## Deploy

```bash
cd /home/opc/desktopremote/server   # atau folder hasil extract zip ini
docker compose build signaling
docker compose up -d --force-recreate signaling
docker exec vps-signaling-1 printenv AG_DEFAULT_BRIDGE_ID
curl -s https://remote.agoy507.my.id/ag/health
```

## Tes (opsional, sebelum deploy)

```bash
cp -r signaling /tmp/relay-test
cd /tmp/relay-test && npm install --omit=dev && npm test   # harus 15 pass
```

## Rollback

Backup kode lama ada di server PC B:
`/home/opc/desktopremote/server/signaling.bak-20261202-pinrouting`
(Copy kembali ke `signaling/`, lalu build + recreate seperti di atas.)
