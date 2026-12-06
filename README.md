
# Spicetify Tweaks
My Spotify extensions, themes and tweaks for [Spicetify](https://spicetify.app/) 🎧

Install them from the Spicetify Marketplace, or clone this repo and run `./install.ps1` 🚀
## What's inside

 - **Podcast Lyrics**: synced, clickable transcript for podcast episodes (made for *Philosophize This!*). The current sentence and each word light up as they are spoken; click any line to jump there. Open it with the lines icon in the top bar. Uses Spotify's own read-along transcripts, so it only works for episodes Spotify has transcribed.
 - **Podcast Loud**: makes quiet podcasts louder. While an episode plays it sets Spotify's volume level to *Loud* and turns on podcast loudness balancing; when music plays your own settings come back. Spotify can't go past 100% volume from inside the app, so for a bigger boost use Windows *Loudness Equalization* or Equalizer APO.

 - **Subtitle Overlay** (Windows app, optional): shows the podcast transcript as subtitles on top of every window, so you can read along in your browser or a game. Clicks pass straight through it. Tray icon → *Settings* to change font size, colors, background, position (*Move subtitles*), fade-on-hover and start with Windows. Show / hide anytime with **Ctrl + Alt + S**. Works over windowed and borderless-fullscreen games, not over exclusive fullscreen. Needs Podcast Lyrics in Spotify.

![Podcast Lyrics](assets/podcast-lyrics.png)
## Install manually

```powershell
git clone https://github.com/MuchaSsak/spicetify-tweaks
cd spicetify-tweaks
./install.ps1
```

`install.ps1` also builds Subtitle Overlay into `%LOCALAPPDATA%\SubtitleOverlay` and starts it, if the [.NET 10 SDK](https://dotnet.microsoft.com/download) is installed.

Remove one: `spicetify config extensions podcastLyrics.js-` then `spicetify apply`.

The transcript uses an undocumented Spotify endpoint, so a Spotify update could break it.
## Acknowledgements

 - [Spicetify](https://spicetify.app/)
 - [Spicetify Marketplace](https://github.com/spicetify/marketplace)
 - [.NET / WPF](https://dotnet.microsoft.com/)
## License

[MIT](https://choosealicense.com/licenses/mit/)
