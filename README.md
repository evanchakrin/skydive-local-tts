# Skydive Reader

Read an English reply aloud on Windows without sending the text to a web service. Paste a reply, pick a voice, and press **Ctrl+Enter**. Speech runs on the PC.

[Download the Windows app](https://github.com/evanchakrin/skydive-local-tts/releases/latest) · [Add Kokoro voices](#optional-kokoro-voices) · [Build from source](#build-from-source)

![Skydive Reader with a sample reply, voice picker, speed control and playback buttons](docs/reader.png)

## Start listening

1. Download the **win-x64 ZIP** from [Releases](https://github.com/evanchakrin/skydive-local-tts/releases/latest) and extract it into a writable folder.
2. Open `SkydiveReader.exe`. The app uses the English voices installed on your PC. It prefers Mark when available.
3. Paste text into **Reply**, select a voice, and press **Play**. Change speed between 0.65× and 1.80× while playback is stopped.

| Action | Control |
| --- | --- |
| Paste at the cursor | Ctrl+V |
| Replace the whole reply | Ctrl+A, then Ctrl+V in the reply box |
| Play, pause or resume | Ctrl+Enter |
| Stop and return to the beginning | Esc |
| Reset speed | Click the speed value |
| Remove the reply and its undo history | Clear |

Editing the reply stops playback. After a reading finishes, the app keeps up to 8 MiB of audio in memory for immediate replay. Editing, clearing, changing voice or changing speed discards that cache.

## Optional Kokoro voices

**Maple** and **Sol** speak US English. **Vale** speaks UK English. The reader loads Kokoro in the background when you select one of these voices. All three share a single model. The first load can take a few seconds.

Paste a reply or pause briefly while typing. The reader quietly prepares the opening in memory. You can press **Play** right away. If the status already says **Ready**, the opening is buffered. The reader prepares the next sentences during playback, trims excess silence at the edges and retains a short pause for punctuation. Editing the reply or changing voice or speed discards the previous preparation.

Windows Machine Learning uses DirectML on a compatible GPU to turn Kokoro's speech features into audio. The CPU handles pronunciation and timing, and can generate audio if GPU processing is unavailable. Performance depends on the hardware and its current load. Slower machines may still need time to buffer.

Close the reader. With Python 3.10 or later available, run this in PowerShell from the extracted release or project root.

```powershell
.\Source\Build.ps1 -WithKokoro
```

On a fresh installation, this explicit setup step downloads approximately 156 MB from [sherpa-onnx on GitHub](https://github.com/k2-fsa/sherpa-onnx/releases/tag/tts-models) and the [C#](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx/1.13.8) and [Windows x64](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx.runtime.win-x64/1.13.8) packages on NuGet. It verifies pinned checksums, extracts the English voices from Kokoro INT8 v1.1, prepares the two model stages and builds the local helper. Setup uses the Python standard library. The reader runs offline without Python.

**Upgrading from 1.0.x** — Close the reader. Keep the existing `Speech` folder next to the new executable, update the source files, then run the same command above. The build reuses the verified English model in that folder and prepares the faster version offline. Replacing only the reader executable leaves the old helper in use.

## Privacy

- The app has no account, telemetry, cloud speech API or background clipboard reader.
- It sends text to the Windows speech engine or to its local Kokoro helper through anonymous pipes. Audio goes to the Windows output device.
- It writes only your voice and speed to `preferences.txt` beside the executable. It saves no reply history or audio files.
- The Kokoro helper releases the model when you switch to a Windows voice, close the reader, or leave it in the background for about two minutes without speech work. Refocusing the reader loads the selected Kokoro voice again.

## Build from source

Tested on Windows 11 x64. The build uses the Windows .NET Framework C# compiler, WPF and Windows Runtime metadata. The default build needs no package restore, internet, Python, Visual Studio or separate .NET SDK.

```powershell
git clone https://github.com/evanchakrin/skydive-local-tts.git
cd skydive-local-tts
.\Source\Build.ps1
.\SkydiveReader.exe
```

An English voice must be available for playback. The default build also recompiles the helper if the optional components are already present.

### Tests

The smoke tests exercise the compiled executable, text segmentation, voice discovery and speech generation in memory. With Kokoro prepared, they also check speed, voice switching, silent preparation and cancellation. They do not play sound, touch the clipboard or save replies.

```powershell
.\Tests\Smoke.ps1
# After optional Kokoro setup, include all three neural voices
.\Tests\Smoke.ps1 -Kokoro
```

See [component notes and upstream licenses](Licenses/Components.txt) for versions, model provenance and English voice packaging details.
