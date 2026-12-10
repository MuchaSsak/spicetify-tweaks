// NAME: Podcast Lyrics
// AUTHOR: MuchaSsak
// DESCRIPTION: Synced, clickable transcript for podcast episodes (uses Spotify's own read-along transcripts).

(function podcastLyrics() {
  const S = window.Spicetify;
  if (!S || !S.Player || !S.Player.data || !S.CosmosAsync || !S.Topbar || !S.URI) {
    setTimeout(podcastLyrics, 300);
    return;
  }

  const ENDPOINT = (id) =>
    `https://spclient.wg.spotify.com/transcript-read-along/v2/episode/${id}?format=json`;
  const ICON =
    '<svg viewBox="0 0 16 16" width="16" height="16" fill="currentColor"><path d="M2 3h12v1.5H2zm0 3.5h9V8H2zm0 3.5h12v1.5H2zm0 3.5h7V15H2z"/></svg>';

  const cache = new Map(); // episodeId -> lines[] | null  (Spotify's own transcript)
  const accurate = new Map(); // episodeId -> lines[] made by the overlay app (Whisper), shown instead
  const metas = new Map(); // episodeId -> episode details for the overlay (show, title, ...)
  let lines = null;
  // what the panel shows: the accurate transcript once the overlay made one, else Spotify's
  const view = () => (currentId && accurate.get(currentId)) || lines;
  let currentId = null;
  let activeIdx = -1;
  let userScrollUntil = 0;
  let open = false;

  // ---------- styles ----------
  const style = document.createElement("style");
  style.textContent = `
#pl-panel{position:fixed;top:64px;right:16px;bottom:96px;width:min(440px,40vw);z-index:9999;
  background:var(--spice-main,#121212);color:var(--spice-text,#fff);border-radius:12px;
  box-shadow:0 8px 32px rgba(0,0,0,.6);display:none;flex-direction:column;overflow:hidden;
  border:1px solid rgba(255,255,255,.08)}
#pl-panel.open{display:flex}
#pl-head{display:flex;align-items:center;gap:8px;padding:12px 16px;font-weight:700;font-size:14px;
  border-bottom:1px solid rgba(255,255,255,.08)}
#pl-head span{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
#pl-head button{background:none;border:0;color:inherit;cursor:pointer;font-size:18px;opacity:.7}
#pl-head button:hover{opacity:1}
#pl-body{flex:1;overflow-y:auto;padding:40% 20px;scroll-behavior:smooth}
.pl-line{font-size:20px;line-height:1.45;font-weight:700;margin:0 0 14px;cursor:pointer;
  opacity:.35;transition:opacity .25s,color .25s}
.pl-line:hover{opacity:.7}
.pl-line.past{opacity:.5}
.pl-line.active{opacity:1;color:var(--spice-button,#1ed760)}
.pl-line.active span{opacity:.45;transition:opacity .12s}
.pl-line.active span.said{opacity:1}
.pl-line.heading{font-size:13px;text-transform:uppercase;letter-spacing:.08em;opacity:.6}
#pl-msg{padding:24px;opacity:.7;font-size:14px}
`;
  document.head.appendChild(style);

  // ---------- panel ----------
  const panel = document.createElement("div");
  panel.id = "pl-panel";
  panel.innerHTML =
    '<div id="pl-head"><span>Transcript</span><button id="pl-reload" title="Reload transcript">↻</button><button id="pl-close" title="Close">✕</button></div><div id="pl-body"></div>';
  document.body.appendChild(panel);
  const body = panel.querySelector("#pl-body");
  const head = panel.querySelector("#pl-head span");
  panel.querySelector("#pl-close").onclick = () => setOpen(false);
  panel.querySelector("#pl-reload").onclick = () => reload();
  body.addEventListener("wheel", () => (userScrollUntil = Date.now() + 4000), { passive: true });
  body.addEventListener("touchmove", () => (userScrollUntil = Date.now() + 4000), { passive: true });

  const button = new S.Topbar.Button("Podcast transcript (Ctrl+Shift+T)", ICON, () => setOpen(!open), false);

  function setOpen(v) {
    open = v;
    panel.classList.toggle("open", v);
    button.active = v;
    if (v) {
      const prev = body.children[activeIdx];
      if (prev && view()) {
        prev.classList.remove("active");
        prev.textContent = view()[activeIdx].text;
      }
      activeIdx = -1;
      userScrollUntil = 0;
      tick();
    }
  }

  // ---------- parsing ----------
  function textOf(node) {
    if (!node || typeof node !== "object") return "";
    if (node.sentence && typeof node.sentence.text === "string") return node.sentence.text;
    if (typeof node.text === "string") return node.text;
    if (typeof node.title === "string") return node.title;
    for (const k of ["text", "title", "fallback", "sentence"]) {
      const t = textOf(node[k]);
      if (t) return t;
    }
    return "";
  }

  function parse(json) {
    const raw = json && (json.section || json.sections || json.transcript?.section || json.transcript?.sections);
    const sections = Array.isArray(raw) ? raw : [];
    const out = [];
    for (const s of sections) {
      const ms = Number(s.startMs ?? s.start_ms ?? s.startTimeMs ?? 0);
      const isHeading = !!s.title && !s.text;
      const t = textOf(s).trim();
      if (!t) continue;
      const sent = s.text && s.text.sentence;
      // keep only words with usable timings: one bad entry used to make the overlay drop the episode
      const words =
        sent && Array.isArray(sent.highlight)
          ? sent.highlight
              .map((w) => ({ startMs: Number(w && w.startMs), numChars: Number(w && w.numChars) }))
              .filter((w) => Number.isFinite(w.startMs) && Number.isFinite(w.numChars) && w.numChars >= 0)
          : null;
      out.push({ ms: Number.isFinite(ms) ? ms : 0, text: t, heading: isHeading, words: words && words.length ? words : null });
    }
    out.sort((a, b) => a.ms - b.ms);
    out.language = (json && json.language) || "en";
    return out.length ? out : null;
  }

  // A Spotify request that never settles must not leave the panel stuck on "Loading…".
  const withTimeout = (p, ms) =>
    Promise.race([p, new Promise((_, rej) => setTimeout(() => rej(new Error("timeout")), ms))]);

  // Only a real answer is cached: a network error / timeout is retried, so one hiccup
  // doesn't make an episode look like it has no transcript until Spotify restarts.
  async function fetchTranscript(id) {
    if (cache.has(id)) return cache.get(id);
    for (let attempt = 0; attempt < 4; attempt++) {
      if (attempt) await new Promise((r) => setTimeout(r, 1500 * attempt));
      try {
        const json = await withTimeout(S.CosmosAsync.get(ENDPOINT(id)), 15000);
        // Cosmos returns errors as objects: 404 = Spotify made no transcript (final), anything else = retry
        if (json && typeof json.code === "number" && json.code !== 404 && !json.section && !json.sections)
          throw new Error(`HTTP ${json.code} ${json.message || ""}`);
        const res = parse(json);
        log(
          res
            ? `transcript ${id}: ${res.length} lines`
            : `transcript ${id}: nothing usable, keys=${json && typeof json === "object" ? Object.keys(json).join(",") : typeof json} body=${JSON.stringify(json).slice(0, 400)}`
        );
        cache.set(id, res);
        return res;
      } catch (e) {
        console.warn(`[podcastLyrics] transcript fetch failed (try ${attempt + 1})`, e);
        log(`transcript ${id}: try ${attempt + 1} failed: ${(e && (e.message || e.status)) || e} ${JSON.stringify(e).slice(0, 300)}`);
      }
    }
    return null; // not cached: next time the episode plays it's tried again
  }

  // Show name, title, description, length, date: the overlay uses them to find the episode's
  // public MP3 and as spelling hints for names. Web API first, player metadata as fallback.
  async function fetchMeta(id, item) {
    if (metas.has(id)) return metas.get(id);
    const md = (item && item.metadata) || {};
    let meta = {
      show: (item && item.show && item.show.name) || md.album_title || md.show_name || "",
      publisher: (item && item.show && item.show.publisher) || md.artist_name || "",
      title: (item && item.name) || md.title || "",
      description: "",
      durationMs: Number((item && item.duration && item.duration.milliseconds) || md.duration || 0),
      releaseDate: "",
    };
    try {
      const e = await withTimeout(
        S.CosmosAsync.get(`https://api.spotify.com/v1/episodes/${id}?market=from_token`),
        8000
      );
      if (e && e.name) {
        meta = {
          show: (e.show && e.show.name) || meta.show,
          publisher: (e.show && e.show.publisher) || meta.publisher,
          title: e.name,
          description: e.description || "",
          durationMs: Number(e.duration_ms) || meta.durationMs,
          releaseDate: e.release_date || "",
          language: e.language || (Array.isArray(e.languages) && e.languages[0]) || "",
        };
      }
    } catch (err) {
      console.warn("[podcastLyrics] episode details fetch failed", err);
    }
    metas.set(id, meta);
    return meta;
  }

  // ---------- render ----------
  function render() {
    body.innerHTML = "";
    activeIdx = -1;
    if (!currentId) {
      body.innerHTML = '<div id="pl-msg">Play a podcast episode to see its transcript.</div>';
      return;
    }
    if (lines === undefined) {
      body.innerHTML = '<div id="pl-msg">Loading transcript…</div>';
      return;
    }
    if (!view()) {
      body.innerHTML = cache.has(currentId)
        ? '<div id="pl-msg">Spotify has no transcript for this episode. If Subtitle Overlay is running with <i>Accurate transcript</i> on, it is making one from the episode audio: it appears here in a few minutes.</div>'
        : '<div id="pl-msg">Couldn\'t reach Spotify for the transcript. Retrying automatically… (or press ↻)</div>';
      return;
    }
    const frag = document.createDocumentFragment();
    view().forEach((l, i) => {
      const p = document.createElement("p");
      p.className = "pl-line" + (l.heading ? " heading" : "");
      p.textContent = l.text;
      p.dataset.i = i;
      p.onclick = () => {
        S.Player.seek(Math.max(0, l.ms + syncOffset()));
        userScrollUntil = 0;
      };
      frag.appendChild(p);
    });
    body.appendChild(frag);
    tick();
  }

  function findIdx(ms) {
    const ls = view();
    let lo = 0, hi = ls.length - 1, ans = -1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (ls[mid].ms <= ms) { ans = mid; lo = mid + 1; } else hi = mid - 1;
    }
    return ans;
  }

  // Split a line into word spans using Spotify's per-word timings.
  function wordify(el, line) {
    if (!line.words) return;
    el.textContent = "";
    let pos = 0;
    for (const w of line.words) {
      const span = document.createElement("span");
      span.textContent = line.text.slice(pos, pos + w.numChars);
      span.dataset.ms = w.startMs;
      pos += w.numChars;
      el.appendChild(span);
    }
    if (pos < line.text.length) el.appendChild(document.createTextNode(line.text.slice(pos)));
  }

  // Playback position in ms, honouring podcast speed (getProgress() assumes 1x).
  function speed() {
    const d = S.Player.data;
    const s = d && Number(d.speed);
    return s > 0 ? s : 1;
  }
  function position() {
    const d = S.Player.data;
    if (d && typeof d.positionAsOfTimestamp === "number" && typeof d.timestamp === "number") {
      if (!S.Player.isPlaying()) return d.positionAsOfTimestamp;
      return d.positionAsOfTimestamp + (Date.now() - d.timestamp) * speed();
    }
    return S.Player.getProgress();
  }

  function tick() {
    const ls = view();
    if (!open || !ls) return;
    const now = position() - syncOffset() + 150;
    const idx = findIdx(now);
    const els = body.children;
    if (idx !== activeIdx) {
      const prev = els[activeIdx];
      if (prev && ls[activeIdx]) {
        prev.classList.remove("active");
        prev.textContent = ls[activeIdx].text;
      }
      for (let i = 0; i < els.length; i++) els[i].classList.toggle("past", i < idx);
      activeIdx = idx;
      const el = els[idx];
      if (el) {
        el.classList.add("active");
        wordify(el, ls[idx]);
        if (Date.now() > userScrollUntil) {
          body.scrollTop = el.offsetTop - body.clientHeight / 2 + el.clientHeight / 2;
        }
      }
    }
    const cur = els[activeIdx];
    if (cur) for (const sp of cur.children) sp.classList.toggle("said", Number(sp.dataset.ms) <= now);
  }
  setInterval(tick, 100);

  // ---------- desktop subtitle overlay bridge (optional companion app) ----------
  // Sends the whole transcript once to SubtitleOverlay.exe (ws://127.0.0.1:47823), then only
  // play / pause / seek / speed changes. The overlay runs its own clock, so it stays in sync even
  // when Spotify is in the background and Chromium throttles this page's timers.
  let ws = null;
  let sentTranscript = null;
  const offsets = new Map(); // episodeId -> { ms, status } from the overlay's auto-sync
  function syncOffset() {
    const o = currentId && offsets.get(currentId);
    return o ? o.ms : 0;
  }
  let retryMs = 3000;
  function connect() {
    try {
      ws = new WebSocket("ws://127.0.0.1:47823");
    } catch (e) {
      ws = null;
    }
    if (!ws) return setTimeout(connect, retryMs);
    ws.onopen = () => {
      retryMs = 3000;
      sentTranscript = null;
      flushLogs();
      sync();
    };
    ws.onclose = () => {
      ws = null;
      retryMs = Math.min(retryMs * 2, 30000);
      setTimeout(connect, retryMs);
    };
    ws.onerror = () => {};
    ws.onmessage = (e) => {
      // overlay measured how far the audio is ahead of the transcript (ads) -> use it here too
      try {
        const m = JSON.parse(e.data);
        if (m.type === "offset") offsets.set(m.id, { ms: Number(m.ms) || 0, status: m.status });
        // overlay finished a more accurate transcript (same timeline as Spotify's): show it here too
        if (m.type === "accurate" && Array.isArray(m.lines)) {
          accurate.set(
            m.id,
            m.lines.map((l) => ({
              ms: l.ms,
              text: l.text,
              heading: false,
              words: l.words.map(([startMs, numChars]) => ({ startMs, numChars })),
            }))
          );
          if (m.id === currentId) render();
        }
        // tray menu → "Reload transcript" in the overlay app
        if (m.type === "reload") reload();
        if (m.type === "accurate-off") {
          accurate.delete(m.id);
          if (m.id === currentId) render();
        }
      } catch (err) {}
    };
  }
  connect();

  const send = (o) => ws && ws.readyState === 1 && ws.send(JSON.stringify(o));
  // diagnostics end up in %LOCALAPPDATA%\SubtitleOverlay\spotify.log (queued until the overlay connects)
  const pendingLogs = [];
  function log(text) {
    console.log("[podcastLyrics]", text);
    pendingLogs.push(text);
    if (pendingLogs.length > 50) pendingLogs.shift();
    flushLogs();
  }
  function flushLogs() {
    while (ws && ws.readyState === 1 && pendingLogs.length) send({ type: "log", text: pendingLogs.shift() });
  }
  function sync() {
    if (!ws || ws.readyState !== 1) return;
    // Spotify answered "no transcript" (cached null): still hand the episode to the overlay with no
    // lines, so it transcribes the public audio itself (Whisper) and uses those timings
    const missing = !!currentId && lines === null && cache.has(currentId);
    const id = lines || missing ? currentId : null;
    if (id !== sentTranscript) {
      sentTranscript = id;
      const meta = metas.get(id) || null;
      if (!id) send({ type: "clear" });
      else
        send({
          type: "transcript",
          id,
          language: (lines && lines.language) || (meta && meta.language) || "en",
          meta, // lets the overlay find the episode's public audio
          lines: (lines || [])
            .filter((l) => !l.heading)
            .map((l) => ({
              ms: l.ms,
              text: l.text,
              words: (l.words || []).map((w) => [Number(w.startMs), w.numChars]),
            })),
        });
    }
    if (id) send({ type: "state", ms: Math.round(position()), playing: S.Player.isPlaying(), speed: speed() });
  }
  setInterval(sync, 1000); // heartbeat; may slow down in background, that's fine
  S.Player.addEventListener("onplaypause", sync);
  try {
    // fires on seek / pause / speed change, also while Spotify is in the background
    S.Platform.PlayerAPI._events.addListener("update", sync);
  } catch (e) {}

  // ---------- track changes ----------
  async function onChange() {
    const item = S.Player.data && S.Player.data.item;
    const uri = item && item.uri;
    const isEpisode = !!uri && uri.startsWith("spotify:episode:");
    const id = isEpisode ? uri.split(":")[2] : null;
    if (id === currentId) return;
    currentId = id;
    head.textContent = isEpisode ? item.name || "Transcript" : "Transcript";
    if (!isEpisode) {
      lines = null;
      render();
      sync();
      return;
    }
    log(`episode ${id} "${item.name || ""}"`);
    lines = undefined;
    render();
    sync();
    const [res] = await Promise.all([fetchTranscript(id), fetchMeta(id, item)]);
    if (id !== currentId) return;
    lines = res;
    render();
    sync();
    // auto repair: the request failed (not "no transcript"), so try again in a bit
    if (!res && !cache.has(id)) {
      clearTimeout(retryTimer);
      retryTimer = setTimeout(() => currentId === id && !lines && reload(), 30000);
    }
  }
  let retryTimer = 0;

  // Manual repair: forget what we have for this episode, fetch it again and resend it to the overlay.
  function reload() {
    const id = currentId;
    if (!id) return;
    cache.delete(id);
    metas.delete(id);
    sentTranscript = null;
    currentId = null; // so onChange treats it as a new episode
    onChange();
  }

  S.Player.addEventListener("songchange", onChange);
  onChange();

  // ---------- extra ways to open the panel ----------
  try {
    new S.Playbar.Button("Podcast transcript", ICON, () => setOpen(!open), false, false, true);
  } catch (e) {}
  // Ctrl+Shift+T (plain listener: Spicetify.Keyboard doesn't fire in current Spotify builds)
  document.addEventListener(
    "keydown",
    (e) => {
      if (e.ctrlKey && e.shiftKey && !e.altKey && e.code === "KeyT") {
        e.preventDefault();
        e.stopPropagation();
        setOpen(!open);
      }
    },
    true
  );
  window.__podcastLyrics = { fetchTranscript, parse, ENDPOINT };
})();
