# Madness Interactive Reloaded — Unofficial Android Port

> **Unofficial Community Port:** This is an **unofficial native Android (`net9.0-android`) port** of [*Madness Interactive Reloaded*](https://github.com/studio-minus/madness-interactive-reloaded) (v0.51.1) originally created by **Studio Minus**. It is not affiliated with or endorsed by Studio Minus.
>
> **License:** Distributed under the **GNU General Public License v3.0 (GPL-3.0)**, matching upstream. The original [`LICENSE`](LICENSE) and third-party [`NOTICE.txt`](src/MadnessInteractiveReloaded/NOTICE.txt) files are preserved intact.

---

## AI-Assisted Development Disclosure

AI coding assistants were used heavily throughout this port to help write, debug, refactor, and optimize the Android backend (`Walgelijk.Android`), GLSL ES 3.00 transpiler, software audio mixer, hardware MP4 cutscene playback, touch-control overlay, and `.NET 9` Android AOT/trimming configuration, alongside manual direction, debugging, and testing on physical Android hardware.

---

## How to Install (Android)

**Requirements:** Android 7.0+ (`minSdk 24`), `arm64-v8a` device, OpenGL ES 3.0+ GPU.

1. Download the signed `.apk` from this fork's **Releases** page (or from a GitHub Actions workflow artifact).
2. Enable **Install unknown apps** for your browser/file manager (or install via ADB):
   ```sh
   adb install -r --no-incremental com.studiominus.mir-Signed.apk
   ```
   *(Using `--no-incremental` is recommended for large APKs so Android does not drop an incremental streaming session.)*
3. **If `base.waa` is not bundled inside the APK:** Obtain `base.waa` from the official PC release of *Madness Interactive Reloaded* (v0.51.1) — located in `resources/base.waa` — and either:
   - Place it in `src/MadnessInteractiveReloaded.Android/Assets/resources/base.waa` before building your own APK (see below), **or**
   - Copy it into the app's writable internal `files/resources/base.waa` directory (if using a debuggable build via `adb` `run-as`, or on a rooted device). At runtime, the app sets `Environment.CurrentDirectory` to `Context.FilesDir` and loads `resources/*.waa`.

---

## How to Build from Source (Android)

**Requirements:**
- Git
- [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)
- Android Workload (`dotnet workload install android`)
- Android SDK (API 35, `platform-tools`, `build-tools`) and JDK 17 (either via standard `ANDROID_HOME` / `ANDROID_SDK_ROOT` and `JAVA_HOME` environment variables, or passed to `dotnet build` with `-p:AndroidSdkDirectory=...` / `-p:JavaSdkDirectory=...`)

1. **Clone with submodules:**
   ```sh
   git clone --recursive <your-fork-url>
   cd madness-interactive-reloaded
   ```
   *(If already cloned without `--recursive`, run `git submodule update --init --recursive`.)*

2. **Install the .NET Android workload (one-time):**
   ```sh
   dotnet workload install android
   ```

3. **Pack `base.waa` (optional, to bundle game assets inside the APK):**
   Building the PC project (`src/MadnessInteractiveReloaded/MIR.csproj`) runs its `PostBuild` packer (`MIR --mode pack --input base --output resources/base.waa`), producing `resources/base.waa`. Copy that file to:
   ```
   src/MadnessInteractiveReloaded.Android/Assets/resources/base.waa
   ```
   *(Large `.waa` files and compiled `.apk`/`.aab` outputs are excluded by `.gitignore`.)*

4. **Build the Android APK:**
   - **Release (`arm64-v8a`, Full AOT — recommended for gameplay):**
     ```sh
     dotnet build src/MadnessInteractiveReloaded.Android/MadnessInteractiveReloaded.Android.csproj -c Release
     ```
     Output: `src/MadnessInteractiveReloaded.Android/bin/Release/net9.0-android/android-arm64/com.studiominus.mir-Signed.apk`
   - **Debug (`arm64-v8a` + `x64`, fast JIT iteration):**
     ```sh
     dotnet build src/MadnessInteractiveReloaded.Android/MadnessInteractiveReloaded.Android.csproj -c Debug
     ```
     Output: `src/MadnessInteractiveReloaded.Android/bin/Debug/net9.0-android/com.studiominus.mir-Signed.apk`

---

## Major Changes in This Port

Per GPL-3.0, here is a summary of the modifications made on top of upstream *Madness Interactive Reloaded* (v0.51.1):

### New Projects
- **`src/Walgelijk.Android/`** — Custom OpenGL ES 3.0 backend for Walgelijk (`net9.0-android`, API 24+):
  - `Graphics/GL30.cs` — Direct `[DllImport("libGLESv3.so")]` P/Invoke bindings (zero JNI overhead per draw call).
  - `Graphics/GlslEs3Transpiler.cs` — Runtime GLSL 330 → `#version 300 es` transpiler (handles uniform defaults, precision qualifiers, strict ES typing, and `slashTex` border clamping).
  - `Graphics/AndroidGraphics.cs` — Full `IGraphics` implementation with shared GL program caching, state/uniform shadow caching, instancing, FBO depth/stencil, thread-safe deferred GL operations, zero-boxing `SetUniform<T>`, and GPU-only `GL_TEXTURE_EXTERNAL_OES` video blitting. Also avoids calling `Walgelijk.Texture.DisposeLocalCopy()` (which invokes blocking `GC.Collect()`) and avoids double-freeing `VertexBuffer<T>`'s borrowed `MemoryHandle` (`GCHandle`).
  - `Window/AndroidWindow.cs` & `AndroidWindowRenderTarget.cs` — EGL14 GLES 3.0 context on a dedicated game thread bound to `SurfaceView`, synchronized surface teardown, EGL context recovery, and hardware-scaled 720p virtual resolution (`TargetVirtualHeight = 720`).
  - `Window/AndroidInputHandler.cs` — Thread-safe touch, twin-stick aim/auto-fire, hardware keyboard, and deferred-release input bridge into `Walgelijk.InputState`.
  - `Audio/AndroidAudioRenderer.cs` — Pure-C# 44.1 kHz stereo float software mixer streaming to `Android.Media.AudioTrack` with pooled voices (fixed + streaming NVorbis OGG, real-time pitch shifting, 2D spatial attenuation, audio focus suspend/ducking).
  - `Video/AndroidVideo.cs` — Hardware-accelerated MP4 cutscene playback via `MediaPlayer` + `SurfaceTexture` → `RenderTexture`.
  - `Logging/AndroidLogcatLogger.cs` — Routes engine logs to Android Logcat.
- **`src/MadnessInteractiveReloaded.Android/`** — Android host application (`AssemblyName=MIR` so Newtonsoft.Json `$type` entries resolve unchanged):
  - `MainActivity.cs` — Immersive landscape host, audio focus listener, per-frame gameplay snapshot bridge, and background game-thread launcher.
  - `EntryAssemblyPatch.cs` — Invokes .NET 9 Android CoreLib's `Assembly.SetEntryAssembly(Assembly)` via reflection so `Walgelijk.Game` gets a non-null entry assembly.
  - `AssetBootstrapper.cs` — Extracts bundled `Assets/resources/**` into `Context.FilesDir` on first launch or version bump.
  - `TouchOverlayView.cs` — Dedicated twin-stick touch controls (left movement stick, right 360° aim stick with toggleable outer-ring auto-fire), MIR-accurate action buttons, dynamic ability pills, contextual cutscene skip / death retry / Experiment rotation controls, and a top-center utility bar with a dedicated **`TAB`** button for Experiment mode and **`PAD`** visibility toggle.
  - `CrashLogger.cs` — Global unhandled-exception logger writing stack traces and device/GPU metadata to `Android/data/com.studiominus.mir/files/last_crash.txt` (readable without ADB).
  - `MadnessInteractiveReloaded.Android.csproj` — Debug (JIT, `arm64;x64`) and Release (`arm64-v8a`, Full AOT, `TrimMode=partial` with `System.Private.CoreLib` kept untrimmed via `TrimMode="copy"` and `_TrimmerKeepMetadata=all`).
  - `ProgramShim.cs` & `AndroidManifest.xml`.

### Minimal `#if ANDROID` Changes in Upstream MIR (`src/MadnessInteractiveReloaded/`)
Desktop `MIR.csproj` behavior is preserved via `#if ANDROID` / `#if !ANDROID`:
- Constructor injection for `(Window?, AudioRenderer?)` and `[MethodImpl(MethodImplOptions.NoInlining)]` startup phase isolation in `MadnessInteractiveReloaded.cs` (prevents Mono Full AOT from hoisting `beforefieldinit` static constructors such as `Draw..cctor()` / `Font..cctor()` ahead of `Game.Main`).
- Explicit static constructors added to runtime-dependent static asset/material/animation holders (`UserData.Paths`, `Animations`, `Materials`, `Sounds`, `Textures`, `CharacterConstants`, `BodyPartMaterialPool`, `ApparelMaterialPool`, `DecalMaterialCreator`, `FlipbookMaterialCreator`, `DoorMaterialPool`) to prevent AOT hoisting, and `UserData.Paths.BaseDir` made lazy.
- Load-time GLES 3.0 shader pre-warming in `Scenes/GameLoadingSteps.cs`.
- Replaced desktop-only APIs with Android equivalents/stubs: `Prefabs.cs` (`ReadPixelRgba`), `SoundEffectPitchSystem.cs` (`OpenALAudioRenderer` guard), `Cutscene.cs` (`AndroidVideo`), `CutsceneSystem.cs` (`slide.OnStop()` on skip), `FileDialog.cs`, `MadnessUtils.cs` (`OpenBrowser`), `BuiltLevelScript.cs` & `LevelScript.cs` (Roslyn scripting), `LevelLoadingScene.cs` (debug exception logging), and unused desktop `using` directives in `DjSystem.cs`, `LevelEditorSystem.cs`, `ThrowableProjectileComponent.cs`, and `Dropdown.cs`.

---

## Known Issues / Current Status

- **Tested hardware:** Runs cleanly in **Release (`arm64-v8a` Full AOT)** on real Android hardware (tested on Adreno 840 / Android 16–17) — menus, Campaign, Experiment mode, SFX/music, shaders, hardware MP4 cutscenes, and twin-stick + `TAB` controls work.
- **Occasional micro-stutters / frame drops:** Release AOT and texture/audio optimizations significantly improved stability, though brief hitches can still occur during heavy asset loads or explicit GC cycles triggered inside Walgelijk.
- **Startup loading text:** Text during the initial opening/loading sequence may not display on Android.
- **Disabled desktop-only features:** Native file open/save dialogs (`FileDialog`), external browser opening (`OpenBrowser`), and runtime C# level scripting (`Microsoft.CodeAnalysis.CSharp.Scripting`) are currently disabled/stubbed on Android.
- **Mods:** Harmony/reflection metadata is preserved, but desktop-oriented mods relying on OpenTK/OpenAL/Roslyn or Windows APIs will not run on Android.
- **16 KB page-size warning (`XA0141`):** `SkiaSharp.NativeAssets.Android 2.88.9` does not yet ship 16 KB page-aligned native binaries (works on 4 KB page-size Android kernels; will need a SkiaSharp bump for strict 16 KB devices).
- **APK size when bundled:** Bundling uncompressed `base.waa` produces a ~700 MB APK.
- **Crash diagnostics:** If the game crashes, check `Internal Storage/Android/data/com.studiominus.mir/files/last_crash.txt` or run:
  ```sh
  adb logcat -s MIR.Crash MIR.Android MIR.Assets MIR.Engine MIR.Video Walgelijk.GL AndroidRuntime
  ```

---

## Upstream *Madness Interactive Reloaded* (PC)

Original repository by **Studio Minus**: <https://github.com/studio-minus/madness-interactive-reloaded>

For downloading or building the official PC version (Windows / Linux):
- Download official PC releases from [Studio Minus Releases](https://github.com/studio-minus/madness-interactive-reloaded/tags).
- Build on PC with `.NET 9 SDK`, `git submodule init && git submodule update --remote`, and `dotnet build` inside `src/MadnessInteractiveReloaded` (or open `MIR.sln` in Visual Studio 2022).
