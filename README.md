# Face Recognition API (.NET 8 / ASP.NET Core)

[![CI](https://github.com/zhu-j-faceonlive/face-recognition-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/zhu-j-faceonlive/face-recognition-dotnet/actions/workflows/ci.yml)

[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](./LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![C#](https://img.shields.io/badge/C%23-12-239120.svg)](https://learn.microsoft.com/dotnet/csharp/)

An **on-premises face recognition** API built with **.NET 8 / C#** and ASP.NET Core Minimal API. It wraps the FaceOnLive **biometric** engine to perform face detection, **1:1 verification**, and **1:N identification**, with passive **liveness** (anti-spoofing) gating so spoofed probes are rejected before any match is attempted. Everything runs **on-premises** — images and biometric templates never leave your infrastructure.

> Part of the [FaceOnLive](https://faceonlive.com) on-premises biometric SDK suite. See the FaceOnLive GitHub org: [github.com/FaceOnLive](https://github.com/FaceOnLive).

## Features

- **Face detection** with bounding boxes, 5-point landmarks, and a per-face passive-liveness score.
- **1:1 verification** — compare two images and get a similarity score plus a match decision.
- **1:N identification** — search a probe against an enrolled gallery and get ranked candidates.
- **Liveness gating** — anti-spoofing check applied before identification.
- **On-premises** — no cloud calls; the licensed native engine runs locally.
- **Builds without the SDK** — the native engine is bound at runtime via P/Invoke `[DllImport]`, so `dotnet build` works with only the .NET 8 SDK.
- Clean ASP.NET Core Minimal API with RFC 7807 problem-details error responses.

## Requirements

- **.NET 8 SDK** — https://dotnet.microsoft.com/download
- The **FaceOnLive .NET Face SDK** native library (`libfaceonlive.dll` / `.so` / `.dylib`) and a **license key**. Get a free trial at [faceonlive.com](https://faceonlive.com).

The native library is only required at **runtime**. You can build and inspect this repo without it.

## Quickstart

```bash
# 1. Restore & build (no SDK needed for this step)
dotnet restore
dotnet build

# 2. Configure your license + native library path
cp .env.example .env
# then edit .env, or export the variables directly:
export FACEONLIVE_LICENSE_KEY=<YOUR_LICENSE_KEY>
export FACEONLIVE_SDK_LIB=/path/to/libfaceonlive.so   # or .dll / .dylib

# 3. Run
dotnet run
# API listens on http://localhost:5000 (see console output)
```

On Windows PowerShell, set env vars with `$env:FACEONLIVE_LICENSE_KEY = "<YOUR_LICENSE_KEY>"`.

Check readiness at any time:

```bash
curl http://localhost:5000/health
```

## API Reference

| Method | Path           | Body (multipart/form-data)     | Returns |
|--------|----------------|--------------------------------|---------|
| GET    | `/health`      | —                              | SDK activation/initialization state + thresholds |
| POST   | `/v1/detect`   | `image`                        | `{ faces: [{ x, y, width, height, livenessScore, landmarks }] }` |
| POST   | `/v1/match`    | `image1`, `image2`             | `{ similarity, isMatch, threshold }` |
| POST   | `/v1/identify` | `image`                        | `{ livenessPassed, probeLivenessScore, candidates: [{ subjectId, similarity, rank }] }` |

Error responses use RFC 7807 problem-details: `400` (bad input), `415` (not multipart), `422` (no face detected), `502`/`503` (SDK error / not initialized).

## Example curl

```bash
# Detect faces + liveness
curl -X POST http://localhost:5000/v1/detect \
  -F "image=@alice.jpg"

# 1:1 verification
curl -X POST http://localhost:5000/v1/match \
  -F "image1=@alice_id.jpg" \
  -F "image2=@alice_selfie.jpg"

# 1:N identification against the enrolled gallery
curl -X POST http://localhost:5000/v1/identify \
  -F "image=@probe.jpg"
```

## How the SDK integration works

The proprietary engine is bound through a single **P/Invoke seam** in [`FaceSdk.cs`](./FaceSdk.cs). The nested `Native` class holds `[DllImport]` declarations pointing at an import name (`libfaceonlive`); a `DllImportResolver` remaps that to whatever `FACEONLIVE_SDK_LIB` points to at runtime.

Because `[DllImport]` resolves the native library **lazily at runtime** (not at build time), this project compiles cleanly with only the .NET 8 SDK installed — the licensed `libfaceonlive.{dll,so,dylib}` only needs to be present when you actually call the endpoints. If the library or license is missing/invalid, the wrapper throws a clear `FaceSdkException` and the API responds with a proper `503`/`502` — it never fabricates match or liveness results.

The wrapper exposes the same high-level shape as the official FaceOnLive managed `FaceSDK` class: `Activate(license, machineType)` (returns `0` = `SDK_SUCCESS`), `Init()`, `DetectFaces(image)`, `ExtractTemplate(image, face)`, and `Compare(t1, t2)` (returns `0.0`–`1.0`). To wire in your licensed build, either match the `EntryPoint` names in `FaceSdk.Native` to your library's exported symbols, or swap the P/Invoke seam for the official managed `FaceSDK` API — the surrounding endpoint code stays the same. Status codes (`SDK_SUCCESS`, `SDK_LICENSE_KEY_ERROR`, `SDK_LICENSE_APPID_ERROR`, `SDK_LICENSE_EXPIRED`, `SDK_NO_ACTIVATED`, `SDK_INIT_ERROR`) are modeled in the `SdkStatus` enum.

## License & links

- Example integration code: **MIT** — see [LICENSE](./LICENSE).
- FaceOnLive: [faceonlive.com](https://faceonlive.com)
- Documentation: [faceonlive.com/docs/](https://faceonlive.com/docs/)
- .NET / Windows Face SDK & other SDKs: [github.com/FaceOnLive](https://github.com/FaceOnLive)
- Contact / licensing: [contact@faceonlive.com](mailto:contact@faceonlive.com)

The FaceOnLive biometric SDK (native library and models) is proprietary and licensed separately from this MIT example code.
