// NAME: Podcast Loud
// AUTHOR: MuchaSsak
// DESCRIPTION: Makes quiet podcasts louder: switches Spotify's volume level to "Loud" and turns on podcast loudness balancing while an episode plays, then restores your settings for music.

(function podcastLoud() {
  const S = window.Spicetify;
  const settings = S && S.Platform && S.Platform.SettingsAPI;
  if (!S || !S.Player || !S.Player.data || !settings) {
    setTimeout(podcastLoud, 300);
    return;
  }

  const LOUD = 2; // Spotify enum: QUIET=0, NORMAL=1, LOUD=2
  const STORE = "podcastLoud:saved";
  const level = settings.quality && settings.quality.volumeLevel;
  const normalize = settings.quality && settings.quality.normalizeVolume;
  const balance = settings.playback && settings.playback.loudnessBalancePodcasts;
  if (!level || !normalize) {
    console.warn("[podcastLoud] volume settings not found in this Spotify version");
    return;
  }

  const get = async (s) => (s ? s.getValue() : undefined);
  const set = async (s, v) => {
    if (s && v !== undefined && v !== null) await s.setValue(v);
  };
  const saved = () => JSON.parse(localStorage.getItem(STORE) || "null");

  async function boost() {
    if (!saved()) {
      localStorage.setItem(
        STORE,
        JSON.stringify({ level: await get(level), normalize: await get(normalize), balance: await get(balance) })
      );
    }
    await set(normalize, true);
    await set(level, LOUD);
    await set(balance, true);
  }

  async function restore() {
    const s = saved();
    if (!s) return;
    await set(level, s.level);
    await set(normalize, s.normalize);
    await set(balance, s.balance);
    localStorage.removeItem(STORE);
  }

  let busy = Promise.resolve();
  function onChange() {
    const uri = S.Player.data && S.Player.data.item && S.Player.data.item.uri;
    const isEpisode = !!uri && uri.startsWith("spotify:episode:");
    busy = busy
      .then(() => (isEpisode ? boost() : uri ? restore() : null))
      .catch((e) => console.warn("[podcastLoud]", e));
  }

  S.Player.addEventListener("songchange", onChange);
  onChange();
})();
