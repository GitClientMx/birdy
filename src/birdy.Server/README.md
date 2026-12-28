# birdy server

A small always-on service for a home server. It keeps a library of the camera's recordings up to date on its
own, so nothing is missed while the desktop app is closed, and lets the app read that library over the network.

It has **no login of its own**. Keep it on your home network and never expose it to the internet, just like the
camera. The connection to the camera is not encrypted.

## Run with Docker

From this folder:

```sh
# 1. Make a .env file with your camera login (this file stays out of git):
cat > .env <<'EOF'
BIRDY_CAMERA_HOST=192.168.1.64
BIRDY_CAMERA_PORT=34567
BIRDY_CAMERA_USER=your-camera-user
BIRDY_CAMERA_PASSWORD=your-camera-password
EOF

# 2. Build and start:
docker compose up -d --build
```

The recordings are kept in a Docker volume (`birdy-library`). The service listens on port 8080.

Check that it runs:

```sh
curl http://localhost:8080/api/health      # -> ok
curl http://localhost:8080/api/status      # -> the current state as JSON
```

## Settings

| Variable | Meaning | Default |
| --- | --- | --- |
| `BIRDY_CAMERA_HOST` | The address of the camera | `127.0.0.1` |
| `BIRDY_CAMERA_PORT` | The DVRIP port | `34567` |
| `BIRDY_CAMERA_USER` | The camera login name | (empty) |
| `BIRDY_CAMERA_PASSWORD` | The camera password | (empty) |
| `BIRDY_LIBRARY` | Where the recordings are stored | `/library` |
| `BIRDY_FFMPEG` | The ffmpeg program, for the video thumbnails | `ffmpeg` |
| `BIRDY_AUTOFETCH` | `0` turns the background fetcher off | on |

## What the app talks to

| Method and path | Does |
| --- | --- |
| `GET /api/health` | Returns `ok` |
| `GET /api/status` | The state, progress and how many recordings are still only on the camera |
| `GET /api/recordings?media=video` or `photo` | The known recordings, newest first |
| `GET /api/file?name=<FileName>` | The downloaded photo or video |
| `GET /api/thumbnail?name=<FileName>` | A small image for the list; `404` when there is none yet |
| `POST /api/favorite` `{ "fileName": "...", "value": true }` | Marks a favorite |
| `POST /api/hidden` `{ "fileName": "...", "value": true }` | Hides a recording |
| `POST /api/removed` `{ "fileName": "..." }` | Removes the downloaded file |
| `POST /api/download` `{ "fileName": "..." }` | Downloads one recording now; `503` when the camera sleeps |
