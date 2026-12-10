
# Spicetify Tweaks
My Spotify extensions, themes and tweaks for [Spicetify](https://spicetify.app/) 🎧

Install them from the Spicetify Marketplace, or clone this repo and run `./install.ps1` 🚀
## What's inside

 - **Podcast Lyrics**: synced, clickable transcript for podcast episodes (made for *Philosophize This!*). The current sentence and each word light up as they are spoken; click any line to jump there. Open / close it anytime with the lines icon (top bar or bottom player bar) or **Ctrl + Shift + T**. If a transcript won't load, it retries on its own; press **↻** in the panel header (or tray icon → *Reload transcript* in Subtitle Overlay) to fetch it again by hand. Uses Spotify's own read-along transcripts, so it only works for episodes Spotify has transcribed.
 - **Podcast Loud**: makes quiet podcasts louder. While an episode plays it sets Spotify's volume level to *Loud* and turns on podcast loudness balancing; when music plays your own settings come back. Spotify can't go past 100% volume from inside the app, so for a bigger boost use Windows *Loudness Equalization* or Equalizer APO.

 - **Subtitle Overlay** (Windows app, optional): shows the podcast transcript as subtitles on top of every window, so you can read along in your browser or a game. Clicks pass straight through it. Tray icon → *Settings* to change font, size, bold, colors, background, position (*Move subtitles*), fade-on-hover, start with Windows and shortcuts. Default shortcuts (change them in Settings): **Ctrl + Alt + S** show / hide, **Ctrl + Alt + O** settings, **Ctrl + Alt + =** / **Ctrl + Alt + -** bigger / smaller text. Gets the whole transcript once and keeps its own clock, so it stays in sync even with Spotify minimized and at any playback speed. **Auto-sync:** Spotify's transcripts often skip the ads that are in the audio, which shifts the text after every ad. The overlay listens to Spotify's audio only (not your mic or games), recognises a few words offline with [Vosk](https://alphacephei.com/vosk/) and realigns the text, and hides it while an ad plays. The English speech model (40 MB) downloads once on first use; nothing is sent anywhere. Log: `%LOCALAPPDATA%\SubtitleOverlay\sync.log`. Manual nudge: **Ctrl + Alt + [** / **]**. Works over windowed and borderless-fullscreen games, not over exclusive fullscreen (e.g. Minecraft Java with Fullscreen on: turn it off and maximize the window instead). Needs Podcast Lyrics in Spotify.

   **Accurate transcript:** Spotify's transcripts are machine-made, with missing punctuation, sentences cut in half and names misheard. While you listen, the overlay quietly makes a better one. It finds the episode's public MP3 in the podcast's RSS feed (via Apple's podcast directory; only the show name is sent), transcribes it on your PC with [Whisper](https://github.com/ggerganov/whisper.cpp), then fixes near-miss names against a glossary (`overlay/glossary.txt`, plus your own `%APPDATA%\SubtitleOverlay\glossary.txt`, plus names in the episode description). Every word is then lined up with Spotify's transcript, so the new text uses the same timing and auto-sync still works. When it's done, a small note appears above the subtitles and the text switches in place, both in the overlay and in the Spotify panel. Each episode is saved, so it's transcribed only once. It runs on the graphics card through Vulkan (NVIDIA, AMD including laptop Radeon graphics, Intel); without one it uses the CPU at low priority. Settings → *Accurate transcript* turns it on or off and sets the quality: *Auto* picks *Best* (large-v3-turbo, ~550 MB) with a graphics card and *Balanced* (small, ~190 MB) otherwise; *Fast* (base, ~60 MB) suits slow laptops. The status line in Settings shows progress. Log: `%LOCALAPPDATA%\SubtitleOverlay\accurate.log`. Only works for podcasts that publish a public feed and that Spotify has a transcript for.

![Podcast Lyrics](assets/podcast-lyrics.png)
## Install manually

Needs [Spotify desktop](https://www.spotify.com/download/windows/) (opened once). Then:

```powershell
git clone https://github.com/MuchaSsak/spicetify-tweaks
cd spicetify-tweaks
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

One run sets up a fresh PC: installs Spicetify + Marketplace and the .NET 10 SDK if missing, enables the extensions, builds Subtitle Overlay into `%LOCALAPPDATA%\SubtitleOverlay`, adds it to the Start Menu, makes it start with Windows and launches it. Re-run it after `git pull` to update. Flags: `-NoOverlay`, `-NoAutostart`.

Remove one: `spicetify config extensions podcastLyrics.js-` then `spicetify apply`.

Remove everything: `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1`. Removes only these tweaks: the extensions, plus the overlay program, settings, shortcut and autostart entry. Spicetify, Marketplace and the .NET SDK stay.

The transcript uses an undocumented Spotify endpoint, so a Spotify update could break it.
## Acknowledgements

 - [Spicetify](https://spicetify.app/)
 - [Spicetify Marketplace](https://github.com/spicetify/marketplace)
 - [.NET / WPF](https://dotnet.microsoft.com/)
 - [Vosk](https://alphacephei.com/vosk/) offline speech recognition (Apache 2.0)
 - [whisper.cpp](https://github.com/ggerganov/whisper.cpp) / [Whisper.net](https://github.com/sandrohanea/whisper.net) speech-to-text (MIT), OpenAI Whisper models (MIT)
 - [NAudio](https://github.com/naudio/NAudio) audio decoding (MIT)
## License

[MIT](https://choosealicense.com/licenses/mit/)
