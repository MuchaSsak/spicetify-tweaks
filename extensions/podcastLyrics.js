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

  const cache = new Map(); // episodeId -> lines[] | null
  let lines = null;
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
.pl-line.heading{font-size:13px;text-transform:uppercase;letter-spacing:.08em;opacity:.6}
#pl-msg{padding:24px;opacity:.7;font-size:14px}
`;
  document.head.appendChild(style);

  // ---------- panel ----------
  const panel = document.createElement("div");
  panel.id = "pl-panel";
  panel.innerHTML =
    '<div id="pl-head"><span>Transcript</span><button id="pl-close" title="Close">✕</button></div><div id="pl-body"></div>';
  document.body.appendChild(panel);
  const body = panel.querySelector("#pl-body");
  const head = panel.querySelector("#pl-head span");
  panel.querySelector("#pl-close").onclick = () => setOpen(false);
  body.addEventListener("wheel", () => (userScrollUntil = Date.now() + 4000), { passive: true });
  body.addEventListener("touchmove", () => (userScrollUntil = Date.now() + 4000), { passive: true });

  const button = new S.Topbar.Button("Podcast transcript", ICON, () => setOpen(!open), true);

  function setOpen(v) {
    open = v;
    panel.classList.toggle("open", v);
    button.active = v;
    if (v) {
      activeIdx = -1;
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
    const sections = json && (json.section || json.sections || json.transcript?.section || []);
    const out = [];
    for (const s of sections) {
      const ms = Number(s.startMs ?? s.start_ms ?? s.startTimeMs ?? 0);
      const isHeading = !!s.title && !s.text;
      const t = textOf(s).trim();
      if (!t) continue;
      out.push({ ms, text: t, heading: isHeading });
    }
    out.sort((a, b) => a.ms - b.ms);
    return out.length ? out : null;
  }

  async function fetchTranscript(id) {
    if (cache.has(id)) return cache.get(id);
    let res = null;
    try {
      res = parse(await S.CosmosAsync.get(ENDPOINT(id)));
    } catch (e) {
      console.warn("[podcastLyrics] transcript fetch failed", e);
    }
    cache.set(id, res);
    return res;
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
    if (!lines) {
      body.innerHTML = '<div id="pl-msg">Spotify has no transcript for this episode.</div>';
      return;
    }
    const frag = document.createDocumentFragment();
    lines.forEach((l, i) => {
      const p = document.createElement("p");
      p.className = "pl-line" + (l.heading ? " heading" : "");
      p.textContent = l.text;
      p.dataset.i = i;
      p.onclick = () => {
        S.Player.seek(l.ms);
        userScrollUntil = 0;
      };
      frag.appendChild(p);
    });
    body.appendChild(frag);
    tick();
  }

  function findIdx(ms) {
    let lo = 0, hi = lines.length - 1, ans = -1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (lines[mid].ms <= ms) { ans = mid; lo = mid + 1; } else hi = mid - 1;
    }
    return ans;
  }

  function tick() {
    if (!open || !lines) return;
    const idx = findIdx(S.Player.getProgress() + 150);
    if (idx === activeIdx) return;
    const els = body.children;
    if (activeIdx >= 0 && els[activeIdx]) els[activeIdx].classList.remove("active");
    for (let i = 0; i < els.length; i++) els[i].classList.toggle("past", i < idx);
    activeIdx = idx;
    const el = els[idx];
    if (el) {
      el.classList.add("active");
      if (Date.now() > userScrollUntil) {
        body.scrollTop = el.offsetTop - body.clientHeight / 2 + el.clientHeight / 2;
      }
    }
  }
  setInterval(tick, 200);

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
      button.disabled = true;
      if (open) setOpen(false);
      render();
      return;
    }
    button.disabled = false;
    lines = undefined;
    render();
    const res = await fetchTranscript(id);
    if (id !== currentId) return;
    lines = res;
    render();
  }

  S.Player.addEventListener("songchange", onChange);
  onChange();
  window.__podcastLyrics = { fetchTranscript, parse, ENDPOINT };
})();
