# Coloring Studio

Turn a photo into a coloring page, color it in the browser, then download or print it.
.NET 10 minimal API with SkiaSharp, and a plain HTML/CSS/JS frontend with no build step.

Photos are processed in memory and dropped as soon as the outlines are returned. Nothing is written
to disk or a database, and file names are never logged.

## Run locally

```bash
dotnet run
```

Then open http://localhost:8081.

## Deploy (Docker on the NUC)

```bash
git clone https://github.com/vusochanskiy11/PaintPlus.git && cd PaintPlus
docker build -t coloring-studio .
docker run -d --name coloring-studio --restart unless-stopped --memory 1g -p 8081:8081 coloring-studio
curl http://localhost:8081/health
```

To update: `git pull`, build again, `docker rm -f coloring-studio`, then repeat the `docker run` line.

**Cloudflare Tunnel:** in the `nuc-home` tunnel, add a public hostname (for example `color.engixy.com`)
pointing to `http://localhost:8081`. If `cloudflared` itself runs in a container, use
`http://192.168.0.240:8081` instead, because `localhost` would be the `cloudflared` container.

**Uptime Kuma:** monitor `http://192.168.0.240:8081/health`, which returns `{"status":"ok"}`.

## API

`POST /api/lineart`, multipart form:

| Field | Value |
| --- | --- |
| `file` | JPEG, PNG or WEBP, up to 10 MB |
| `preset` | `soft`, `balanced` (default) or `bold` |
| `detail` | optional, 0 to 100, overrides the preset |
| `thickness` | optional, 1 to 5, overrides the preset |

Returns the outlines as `image/png`. Errors are JSON, `{"error": "..."}`: 400 unusable image or setting,
413 too large, 429 rate limited, 503 busy.

```bash
curl -F file=@photo.jpg -F preset=bold http://localhost:8081/api/lineart -o outlines.png
```

## Settings

In `appsettings.json`, or as environment variables such as `-e RateLimit__RequestsPerMinute=40`.

| Key | Default | Meaning |
| --- | --- | --- |
| `LineArt:MaxUploadBytes` | 10485760 | Upload cap. The Kestrel body limit follows it. Also change `MAX_UPLOAD_BYTES` in `wwwroot/app.js` and the welcome text. |
| `LineArt:MaxSourcePixels` | 60000000 | Rejects images that would unpack to a huge size |
| `LineArt:MaxOutputSide` | 1600 | Longest side of the outlines, in pixels |
| `LineArt:MaxConcurrentJobs` | 2 | Photos processed at once; others wait up to 20 seconds |
| `RateLimit:RequestsPerMinute` | 20 | Per visitor |
| `RateLimit:MaxConcurrentUploads` | 16 | Across all visitors |
| `RateLimit:ClientIpHeader` | `CF-Connecting-IP` | Where the visitor's address comes from. Set to empty if not behind Cloudflare. |

CORS is not enabled, because the page and the API share an origin.
