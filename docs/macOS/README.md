# Speedwagon STS for macOS

[한국어 시작 안내](README.ko.md) · [기능별 화면 10장](Screenshots.md) · [상세 설명서](Guide.ko.md)

Interpret English and Korean in both directions on Apple Silicon. The Mac app uses SwiftUI, Core Audio and ScreenCaptureKit with the existing .NET interpretation pipeline. It can run locally after the models are installed or connect to a Speedwagon STS server.

[![English speech, Korean and Japanese captions, and measurements in metres in an example meeting](images/conversation.png)](Screenshots.md)

## English quick start

On an Apple Silicon Mac running macOS 14 or later, install Xcode and the .NET 10 SDK. Run these commands from the repository root.

```sh
./script/build_and_run.sh --build
open "dist/Speedwagon STS.app"
```

The build includes the .NET runtime and uses an ad hoc signature. If the app from this checkout is running, the script puts the new build in `dist/Next/` so you can save your conversation before switching.

1. Open the engine settings, choose **On device** and click **Download**. The default models and tools take about 3.7 GB.
2. Click the fairy or **One phrase** to try the microphone. Grant microphone access when prompted.
3. For a video, select **Input → Audio → One app**, choose your browser, set **English → Korean** and **Captions only**, then start that direction. Allow screen and system audio recording when macOS asks.
4. For a meeting, select the input and output devices for each direction before choosing **Start all**. Use headphones to avoid feeding speech back into the microphone.

**On device** is the default. If the saved engine is **Server** and a sign-in prompt appears, select **Use on-device engine** or change the engine in Settings. Start interpretation again when ready. The local engine does not require a Cloudflare login.

## During a meeting

- **Mini** floats the latest captions over other windows. **Convert** (⇧⌘U) shows measurements and dated currency estimates. Refreshing exchange rates uses the network.
- **Board** (⇧⌘B) lets you draw on a blank canvas, a window or a display. Sharing is optional. Choose a local network link or install the optional tunnel helper for an internet link. Anyone with the link can see the shared material. Only share content intended for those participants.
- Enable captions and replies separately from the board link. With local models installed, participants can choose a caption language and type replies. On HTTPS they can also grant microphone access and hold the talk button for up to 12 seconds. End sharing when finished.
- Save the transcript as CSV or review and export a PDF report before quitting. Automatic drafting requires macOS 26 or later, the Foundation Models SDK and an available Apple Intelligence model for the selected language.

Server mode sends audio to the configured server. A local network board uses unencrypted HTTP. An internet board uses a temporary Cloudflare Quick Tunnel. See [sharing and permissions](Guide.ko.md#브라우저-참여).

## Development

The project in `src/SpeedwagonSts.Mac` links the shared C# engine sources. The Mac project defines `MACOS` and loads the Swift UI and native audio bridge from `libSpeedwagonMac.dylib`. Build it separately from the Windows solution.

Run `./script/build_and_run.sh --test` for local checks. Install Node.js to include the browser microphone tests. The checks use a loopback server and do not publish an internet link. See [additional tests](Guide.ko.md#검증) for model requirements and [packaging](Guide.ko.md#배포용-zip-만들기) for a ZIP built from the current commit.

## License

Copyright © 2026 Catswords OSS, Namhyeon Go

This program is free software: you can redistribute it and/or modify it under the terms of the
[GNU General Public License](../../LICENSE) as published by the Free Software Foundation, either version 3 of the License,
or (at your option) any later version. This program is distributed in the hope that it will be useful, but WITHOUT
ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
See [LICENSE](../../LICENSE) for details.

The Mac build uses the following dependencies.

| Component | License | Notes |
|---|---|---|
| [NAudio.Core](https://github.com/naudio/NAudio), [NLayer](https://github.com/naudio/NLayer) | MIT | NuGet |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | MIT | NuGet |
| [llama.cpp](https://github.com/ggml-org/llama.cpp) | MIT | Downloaded when the local engine is installed |
| Whisper models (small, large-v3-turbo) | MIT | Downloaded when the local engine is installed |
| [Cohere Transcribe 2 Nano GGUF](https://huggingface.co/ggml-org/cohere-transcribe-2.0-nano-GGUF) (Cohere) | Apache-2.0 | Downloaded when the local engine is installed |
| [CrispASR](https://github.com/CrispStrobe/CrispASR) | MIT | Runs Cohere 2B or Whisper on the Mac |
| [NaCl.Net](https://github.com/somdoron/NaCl.net) | MPL-2.0 | NuGet (opens the sign-in token sealed by Cloudflare) |
| [Cohere Transcribe 2 GGUF](https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF) (Cohere) | Apache-2.0 | Downloaded when the local engine is installed |
| Hy-MT3 1.8B (Tencent) | Apache-2.0 | Downloaded when the local engine is installed |
| Supertonic code / TTS models (Supertone) | MIT / OpenRAIL-M | Downloaded when the local engine is installed |

Model files and local engine executables are downloaded from their providers during installation under their own licenses. The optional [cloudflared](https://github.com/cloudflare/cloudflared) helper is installed separately for internet board links.
