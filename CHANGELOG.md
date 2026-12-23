# Changelog

All notable changes are listed here. Versions follow [Semantic Versioning](https://semver.org/).
A release is built by pushing a tag `vX.Y.Z`; its notes are the matching section below.

## [Unreleased]

### Added
- Native macOS client for Apple Silicon (macOS 14 or later), built from source: see [docs/macOS](docs/macOS/README.md).
  Contributed by [VibePackr](https://github.com/VibePackr) in #1. The Windows client is unchanged.

### Fixed
- macOS: **Start all** checks the server sign-in once instead of once per direction, a rejected sign-in stops instead of
  reconnecting forever, and the alert offers the on-device engine. By [VibePackr](https://github.com/VibePackr) in #2.
- macOS: the shared board page and its scripts keep loading while all 16 board connections are in use.
  By [VibePackr](https://github.com/VibePackr) in #3.

## [0.2.0] - 2026-12-23

### Added
- English UI. The interface follows the Windows display language (Korean on Korean Windows, English otherwise); choose it with 🌐 on the status bar. Strings live in `Resources/Strings.resx` (English) and `Strings.ko.resx` (Korean).

## [0.1.2] - 2026-12-23

### Fixed
- A direction added with **+ 통역 방향 추가** showed its settings column collapsed (labels only, no fields).

## [0.1.1] - 2026-12-23

### Changed
- English speech recognition: **Cohere Transcribe 2 Nano** (Q8_0, on llama.cpp, CPU) instead of Whisper small.
  On 571 English chunks of a recorded meeting: word error rate 15.0% vs 33.7%, 0.23 s vs 0.44 s per chunk (median), worst 0.5 s vs 6.3 s.
  The local engine downloads the new model (about 470 MB) once.
- Korean speech in an English direction is shown as said and marked **한국어 발화 — 통역 생략** instead of being dropped or mistranslated.
- Hesitations ("uh", "um") are removed from English before translation.

## [0.1.0] - 2026-12-22

First release.

### Interpretation
- Real-time English ↔ Korean speech-to-speech interpretation, any number of directions at once
  (default: my microphone → the other side through VB-Audio Virtual Cable, and the meeting app's audio → my speakers).
- Inputs: microphone, the audio of every app except this one, or a single app (process loopback).
- **전체 대화** (Conversation) tab: every direction in one table, colored per direction; CSV export of recognized and translated text.
- Interpreted speech plays in order on the chosen device; when it falls behind it speeds up (up to 2×, pitch preserved),
  and on the sending side it can skip or turn off speech.

### Local engine (everything on this PC, default)
- Korean speech recognition: **Cohere Transcribe 2** (2B, Q5_K) on CrispASR, on the GPU through Vulkan with CPU fallback.
  English: whisper.cpp `small`.
- Translation: Hy-MT3 1.8B on llama.cpp. Speech: Supertonic 2 (or 3).
- Adaptive speech detection, level correction, noise / filler filters, Korean term correction from the hint list.
- **로컬 엔진…** downloads the engines and models (about 3.4 GB) on first use.

### Server mode
- Client for the `speedwagon-sts` server (WebSocket, reconnects, keepalive).
- Cloudflare Access: **🔑 등록** signs in with the default browser (no extra program); a service token can be used for automation.

### Diagnostics
- Optional recording of input, chunks, interpreted speech and events, for finding the cause of misrecognitions.

### Other
- App and window icon: WelsonJS's official icon (Catswords OSS).
