/*
 * AboutKit for the web: the shared About page as one script, for web apps, WebView apps and Tauri.
 * Copied into each app by `AboutKit/tools/aboutkit.py sync`, with the data bundle next to it in
 * bundle/. Don't edit the copy in an app: change AboutKit/web/aboutkit.js, then sync.
 *
 *   <script src="aboutkit/aboutkit.js"></script>
 *   AboutKit.open({ version: "1.2" });                       // full-window page with a close button
 *   AboutKit.mount(element, { version: "1.2" });             // or inside an element of your page
 *
 * Options:
 *   version   the app's version (shown on the welcome card and in Licences)
 *   bundle    URL of the bundle folder; default: "bundle/" next to this script
 *   data      the bundle's about.json, already loaded (then images still load from `bundle`)
 *   theme     { background, text, accent } as CSS colours; default: taken from the page
 *             (the element's background and text colour, and --accent / --primary / accent-color)
 *   openUrl   function(url) to open links and mailto: (Tauri, WebViews); default: window.open
 *   onClose   called when the page from open() is closed
 * The page lives in a shadow root, so its styles and the app's can't affect each other.
 */
(function () {
  "use strict";
  const SCRIPT_BASE = (document.currentScript && document.currentScript.src) ? new URL(".", document.currentScript.src).href : "";
  const NOTES = [["200", "#E8A13A"], ["100", "#5B86C9"], ["50", "#D9534A"], ["20", "#B87A3D"], ["10", "#4FA65A"]];
  const esc = s => String(s == null ? "" : s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

  // ── Colours, as AboutColors.fromTheme() in the Android version.
  function rgb(css) {
    const probe = document.createElement("span");
    probe.style.color = css; probe.style.display = "none";
    document.body.appendChild(probe);
    const m = getComputedStyle(probe).color.match(/[\d.]+/g) || [0, 0, 0, 0];
    probe.remove();
    return { c: [+m[0], +m[1], +m[2]], a: m.length > 3 ? +m[3] : 1 };
  }
  const hex = c => "#" + c.map(v => Math.round(Math.max(0, Math.min(255, v))).toString(16).padStart(2, "0")).join("");
  const lerp = (a, b, t) => a.map((v, i) => v + (b[i] - v) * t);
  const lum = c => { const [r, g, b] = c.map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };

  function themeFrom(el) {
    let n = el, bg = null;
    while (n && n.nodeType === 1) {
      const c = rgb(getComputedStyle(n).backgroundColor);
      if (c.a > 0.5) { bg = c.c; break; }
      n = n.parentElement;
    }
    if (!bg) bg = matchMedia("(prefers-color-scheme: dark)").matches ? [18, 18, 18] : [255, 255, 255];
    const fg = rgb(getComputedStyle(el).color).c;
    const cs = getComputedStyle(el);
    const varAccent = ["--accent", "--primary", "--color-primary", "--accent-color"].map(v => cs.getPropertyValue(v).trim()).find(Boolean);
    const ac = varAccent || (cs.accentColor && cs.accentColor !== "auto" ? cs.accentColor : "") || (lum(bg) > 0.5 ? "#1a73e8" : "#8ab4f8");
    return { background: hex(bg), text: hex(fg), accent: ac };
  }

  function palette(t) {
    const bg = rgb(t.background).c, fg = rgb(t.text).c, ac = rgb(t.accent).c;
    const light = lum(bg) > 0.5, mix = k => hex(lerp(bg, fg, k));
    return {
      background: hex(bg), panel: light ? hex(lerp(bg, [255, 255, 255], 0.85)) : mix(0.045), panelBorder: mix(0.14), line: mix(0.11),
      control: mix(0.08), controlBorder: mix(0.17), text: hex(fg), textSoft: hex(lerp(fg, bg, 0.08)), muted: hex(lerp(fg, bg, 0.42)), dim: hex(lerp(fg, bg, 0.55)),
      accent: hex(ac), dialog: hex(lerp(bg, ac, light ? 0.06 : 0.08)),
      love: light ? "#D81B60" : "#FF6B81", loveFill: light ? "12%" : "8%", loveFill2: light ? "24%" : "16%", loveBorder: light ? "60%" : "45%",
      loveText: light ? "#AD1457" : "#FFB3C0", gold: light ? "#9A6200" : "#FFC94D",
      shadow: light ? "rgba(0,0,0,.16)" : "rgba(0,0,0,.35)", scrim: light ? "rgba(0,0,0,.4)" : "rgba(0,0,0,.6)",
    };
  }

  // ── The rand notes fan (RandNotes.kt): colours and values only.
  let fanId = 0;
  function notesFan(w, h, shadow) {
    const id = "n" + (++fanId), noteH = h * 0.8, noteW = noteH * 0.5, px = w / 2, py = h * 0.9, top = py - noteH, left = px - noteW / 2, r = noteW * 0.1, inset = noteW * 0.09;
    let s = `<svg width="${w}" height="${h}" viewBox="0 0 ${w} ${h}" style="overflow:visible" aria-hidden="true"><defs>`;
    NOTES.forEach(([, c], i) => { const k = rgb(c).c; s += `<linearGradient id="${id}${i}" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="${hex(lerp(k, [255, 255, 255], .28))}"/><stop offset=".5" stop-color="${c}"/><stop offset="1" stop-color="${hex(lerp(k, [0, 0, 0], .12))}"/></linearGradient>`; });
    s += "</defs>";
    NOTES.forEach(([v], i) => {
      s += `<g transform="rotate(${(i - 2) * 19} ${px} ${py})">
        <rect x="${left + noteW * .05}" y="${top + noteW * .04}" width="${noteW}" height="${noteH}" rx="${r}" fill="${shadow}"/>
        <rect x="${left}" y="${top}" width="${noteW}" height="${noteH}" rx="${r}" fill="url(#${id}${i})"/>
        <rect x="${left + inset}" y="${top + inset}" width="${noteW - inset * 2}" height="${noteH - inset * 2}" rx="${noteW * .05}" fill="none" stroke="rgba(255,255,255,.45)" stroke-width="${noteW * .025}"/>
        <circle cx="${px}" cy="${top + noteH * .56}" r="${noteW * .24}" fill="rgba(255,255,255,.3)"/>
        <text x="${left + inset * 1.6}" y="${top + inset * 1.5 + noteW * .22}" font-size="${noteW * .22}" font-weight="900" fill="#fff" font-family="Roboto, system-ui, sans-serif">${v}</text></g>`;
    });
    return s + "</svg>";
  }

  const CSS = `
  :host { all: initial; display: block; }
  * { box-sizing: border-box; }
  .root { font-family: Roboto, "Segoe UI", system-ui, -apple-system, sans-serif; color: var(--text); background: var(--background); -webkit-font-smoothing: antialiased; }
  .page { max-width: 620px; margin: 0 auto; padding: 12px 12px 0; }
  .card { background: var(--panel); border: 1px solid var(--panelBorder); border-radius: 13px; margin-bottom: 12px; overflow: hidden; }
  .eyebrow { font: 10px/1.2 ui-monospace, "Roboto Mono", Menlo, Consolas, monospace; letter-spacing: 1.4px; text-transform: uppercase; color: var(--accent); padding: 18px 18px 0; margin-bottom: 10px; }
  .body { padding: 0 18px 18px; }
  .mono { font-family: ui-monospace, "Roboto Mono", Menlo, Consolas, monospace; }
  .muted { color: var(--muted); } .soft { color: var(--textSoft); } .dim { color: var(--dim); }
  p { margin: 0; }
  button { font: inherit; color: inherit; background: none; border: 0; padding: 0; cursor: pointer; text-align: inherit; }
  button:focus-visible, .tile:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  .chip { display: inline-block; border-radius: 16px; padding: 7px 12px; font-size: 12px; background: var(--control); border: 1px solid var(--controlBorder); color: var(--textSoft); white-space: nowrap; }
  .chip.hi { background: color-mix(in srgb, var(--accent) 14%, transparent); border-color: color-mix(in srgb, var(--accent) 50%, transparent); color: var(--accent); }
  .chips { display: flex; gap: 6px; flex-wrap: wrap; }
  .head { display: flex; align-items: center; gap: 14px; min-height: 72px; padding: 14px 16px; width: 100%; }
  .head img.sec { width: 44px; height: 44px; }
  .head .t { font-size: 16px; font-weight: 600; color: var(--text); }
  .head .s { font-size: 12px; color: var(--muted); margin-top: 2px; }
  .head .chev { margin-left: auto; font-size: 20px; color: var(--muted); transition: transform .25s; }
  .card.open .chev { transform: rotate(180deg); color: var(--accent); }
  .divider { height: 1px; background: var(--line); margin: 0 18px 14px; }
  .fold-body { display: none; } .card.open .fold-body { display: block; }
  .badge-wrap { position: relative; width: 44px; height: 44px; flex: none; }
  .badge-wrap span { position: absolute; left: 0; right: 0; top: 28.5px; text-align: center; font-size: 8px; font-weight: 900; letter-spacing: .6px; color: #000; }
  .welcome { padding: 18px; }
  .welcome .row { display: flex; align-items: center; gap: 10px; }
  .welcome .glyph { font-size: 28px; color: var(--accent); }
  .welcome .name { font-size: 18px; font-weight: 600; }
  .welcome p { font-size: 14px; line-height: 20px; color: var(--textSoft); margin: 12px 0 14px; }
  .love { display: flex; width: 100%; justify-content: center; align-items: center; gap: 8px; border-radius: 10px; padding: 12px 0;
          background: color-mix(in srgb, var(--love) var(--loveFill), transparent); border: 1px solid color-mix(in srgb, var(--love) var(--loveBorder), transparent);
          color: var(--loveText); font-size: 14px; font-weight: 600; }
  .love .star { font-size: 20px; font-weight: 700; }
  .love.on { background: color-mix(in srgb, var(--love) var(--loveFill2), transparent); }
  .band { display: flex; height: 4px; } .band i { flex: 1; }
  .support { display: flex; gap: 14px; align-items: flex-start; }
  .support p { flex: 1; font-size: 13px; line-height: 19px; color: var(--muted); }
  .donate { display: flex; flex-direction: column; align-items: center; padding: 6px 4px; border-radius: 12px; }
  .donate b { font: 700 10px ui-monospace, "Roboto Mono", Menlo, Consolas, monospace; letter-spacing: 1.2px; color: var(--gold); margin-top: 6px; }
  .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(72px, 1fr)); column-gap: 6px; row-gap: 12px; }
  .tile { display: flex; flex-direction: column; align-items: center; padding: 4px 0; border-radius: 8px; }
  .ic { border-radius: 10px; display: flex; align-items: center; justify-content: center; font-weight: 700; overflow: hidden; flex: none; }
  .tile .nm { font-size: 10px; line-height: 12px; text-align: center; color: var(--textSoft); margin-top: 5px; max-height: 24px; overflow: hidden; }
  .who { font-size: 15px; font-weight: 600; }
  .made .top { display: flex; align-items: center; gap: 14px; }
  .spark { width: 46px; height: 46px; border-radius: 12px; flex: none; display: flex; align-items: center; justify-content: center; font-size: 26px; color: #D97757;
           background: rgba(217,119,87,.15); border: 1px solid rgba(217,119,87,.6); }
  .point { display: flex; margin-top: 12px; } .point .g { width: 26px; flex: none; color: var(--accent); font-weight: 700; font-size: 13px; }
  .point .pt { font-size: 13px; font-weight: 600; color: var(--text); } .point .pd { font-size: 13px; line-height: 18px; color: var(--muted); }
  .release + .release { border-top: 1px solid var(--line); margin-top: 12px; padding-top: 12px; }
  .pill { font: 600 12px ui-monospace, "Roboto Mono", Menlo, Consolas, monospace; color: var(--accent); padding: 3px 8px; border-radius: 6px;
          background: color-mix(in srgb, var(--accent) 12%, transparent); border: 1px solid color-mix(in srgb, var(--accent) 40%, transparent); }
  .lib { display: flex; justify-content: space-between; gap: 8px; padding: 4px 0; }
  .group + .group { margin-top: 14px; }
  .bottombar { position: sticky; bottom: 0; display: flex; justify-content: space-between; align-items: center; width: 100%; padding: 12px 16px; background: var(--panel); border-top: 1px solid var(--panelBorder); font-size: 13px; color: var(--textSoft); }
  .bottombar b { color: var(--accent); }
  .scrim { position: fixed; inset: 0; background: var(--scrim); display: none; align-items: center; justify-content: center; padding: 24px; z-index: 2147483000; }
  .scrim.show { display: flex; }
  .dialog { background: var(--dialog); color: var(--text); border-radius: 28px; padding: 24px; width: 100%; max-width: 420px; max-height: 86vh; overflow-y: auto; box-shadow: 0 12px 40px rgba(0,0,0,.3); }
  .dialog h3 { margin: 0 0 16px; font-size: 22px; font-weight: 400; text-align: center; }
  .dialog pre { white-space: pre-wrap; font: 12px/1.5 ui-monospace, Menlo, Consolas, monospace; color: var(--textSoft); margin: 0; }
  .actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 20px; }
  .actions button { color: var(--accent); font-size: 14px; font-weight: 500; padding: 10px 12px; border-radius: 18px; }
  .actions button.close { color: var(--muted); }
  .shap { display: inline-flex; gap: 10px; align-items: center; border-radius: 10px; padding: 10px 14px; background: var(--control); border: 1px solid var(--controlBorder); }
  .action-btn { display: flex; width: 100%; justify-content: center; align-items: center; gap: 8px; height: 40px; border-radius: 8px; font-size: 13px; font-weight: 600; color: var(--accent);
                background: color-mix(in srgb, var(--accent) 10%, transparent); border: 1px solid color-mix(in srgb, var(--accent) 38%, transparent); }
  .toast { position: fixed; left: 50%; bottom: 72px; transform: translateX(-50%); background: #303033; color: #fff; padding: 10px 16px; border-radius: 20px; font-size: 13px; opacity: 0; transition: opacity .2s; pointer-events: none; z-index: 2147483001; white-space: nowrap; }
  .toast.show { opacity: 1; }
  .topbar { position: sticky; top: 0; z-index: 2; display: flex; align-items: center; gap: 8px; padding: 10px 12px; background: var(--background); border-bottom: 1px solid var(--line); }
  .topbar .x { font-size: 22px; width: 40px; height: 40px; border-radius: 20px; display: flex; align-items: center; justify-content: center; color: var(--text); }
  .topbar { font-family: Roboto, "Segoe UI", system-ui, -apple-system, sans-serif; color: var(--text); }
  .topbar .title { font-size: 20px; color: var(--text); }
  .overlay { position: fixed; inset: 0; overflow-y: auto; z-index: 2147482000; }
  `;

  // WhatsApp when a number is set, else e-mail (like contactUri in the Android version).
  function contactUri(shared, subject) {
    if (shared.whatsapp) return `https://wa.me/${shared.whatsapp.replace(/\D/g, "")}?text=${encodeURIComponent(subject)}`;
    return `mailto:${shared.email}?subject=${encodeURIComponent(subject)}`;
  }
  const mailUri = (shared, subject) => `mailto:${shared.email}?subject=${encodeURIComponent(subject)}`;

  function render(root, d, o) {
    const S = d.shared, T = S.text, P = d.page, base = o.bundle;
    const business = !!P.business;
    const img = p => p ? new URL(p, base).href : "";
    const free = d.apps.filter(a => !a.paid), paid = d.apps.filter(a => a.paid);
    const version = o.version || "";
    const priceLabel = business ? "" : (P.priceLabel || "free");
    const changelog = P.changelog || [], groups = (P.licences && P.licences.groups) || [];

    function appIcon(a, size) {
      const color = a.color || "var(--accent)";
      if (a.icon) return `<div class="ic" style="width:${size}px;height:${size}px;border-radius:${size / 4}px"><img src="${img(a.icon)}" width="${size}" height="${size}" alt=""></div>`;
      const g = a.glyph || a.name.charAt(0);
      return `<div class="ic" style="width:${size}px;height:${size}px;border-radius:${size / 4}px;color:${esc(color)};font-size:${size * ([...g].length === 1 ? .55 : .4)}px;
        background:color-mix(in srgb, ${esc(color)} 18%, transparent);border:1px solid color-mix(in srgb, ${esc(color)} 50%, transparent)">${esc(g)}</div>`;
    }
    function grid(apps, isPaid) {
      let s = `<div class="grid">`;
      apps.forEach(a => s += `<button class="tile" data-app="${esc(a.slug)}">${appIcon(a, 40)}<div class="nm">${esc(a.name)}</div></button>`);
      if (!isPaid) s += `<button class="tile" data-url="${esc(contactUri(S, "I need an app for…"))}"><div class="ic" style="width:40px;height:40px;color:var(--accent);font-size:22px;font-weight:400;background:color-mix(in srgb, var(--accent) 8%, transparent);border:1px solid color-mix(in srgb, var(--accent) 50%, transparent)">+</div><div class="nm">I need an app for…</div></button>`;
      return s + "</div>";
    }
    function fold(id, image, title, summary, body, badge) {
      const icon = badge ? `<div class="badge-wrap"><img class="sec" src="${img(image)}" alt=""><span>${badge}</span></div>` : `<img class="sec" src="${img(image)}" alt="">`;
      return `<div class="card" data-fold="${id}"><button class="head" aria-expanded="false">${icon}<div style="min-width:0"><div class="t">${title}</div><div class="s">${summary}</div></div><div class="chev">⌄</div></button>
        <div class="fold-body"><div class="divider"></div><div class="body">${body}</div></div></div>`;
    }

    const sponsors = (S.sponsors || []).map(s => `<button class="lib" data-url="${esc(s.url)}" style="width:100%"><div><div class="soft" style="font-size:13px;font-weight:600">${esc(s.name)}</div><div class="muted" style="font-size:12px">${esc(s.line)}</div></div><div class="mono dim" style="font-size:10px">${esc(s.tier || "")}</div></button>`).join("");
    const openSource = business ? T.openSourceBusiness : T.openSource;
    const heading = `${esc(P.name)} ${esc(version)} © ${esc(P.copyrightYear || "2026")} ${esc(S.name)}.${business ? "" : " Free to use."}`;

    const html = `
    <div class="page">
      <div class="card welcome">
        <div class="row"><span class="glyph">${esc(P.glyph)}</span><div><div class="name">${esc(P.name)}</div><div class="mono muted" style="font-size:10px">Version ${esc(version)}${priceLabel ? " · " + esc(priceLabel) : ""}</div></div></div>
        <p>${esc(business ? T.welcomeBusiness : T.welcome)}</p>
        <button class="love"><span class="star">☆</span><span class="lt">I love this app</span></button>
      </div>
      ${business ? "" : `
      <div class="card"><div class="band">${NOTES.map(n => `<i style="background:${n[1]}"></i>`).join("")}</div>
        <div class="eyebrow">Support my work</div>
        <div class="body support"><p>${esc(P.supportLine)}</p><button class="donate" aria-label="Donate">${notesFan(84, 58, o.colors.shadow)}<b>DONATE</b></button></div>
      </div>
      <div class="card"><div class="eyebrow">Sponsors</div><div class="body">
        ${sponsors || `<p class="muted" style="font-size:13px;line-height:19px;margin-bottom:10px">${esc(T.sponsorsEmpty)}</p>`}
        <div style="margin-top:${sponsors ? 10 : 0}px"><button class="chip" data-url="${esc(S.sponsorUrl || contactUri(S, "I'd like to sponsor your apps"))}">Become a sponsor →</button></div></div></div>
      ${fold("free", d.images.section_free, "My free apps", `${free.length} apps · tap one to read more`, grid(free, false), "FREE")}`}
      ${paid.length ? `<div class="card"><div class="head"><img class="sec" src="${img(d.images.section_paid)}" alt=""><div><div class="t">Apps for your business</div><div class="s">Paid apps for companies</div></div></div>
        <div class="divider"></div><div class="body"><p class="muted" style="font-size:12px;line-height:17px;margin-bottom:12px">${esc(T.paidIntro)}</p>${grid(paid, true)}</div></div>` : ""}
      <div class="card"><div class="eyebrow">Get in touch</div><div class="body">
        <div class="who">${esc(S.name)}</div><div class="mono" style="font-size:12px;color:var(--accent)">${esc(S.email)}</div>
        <p class="muted" style="font-size:13px;line-height:19px;margin:8px 0 12px">${esc(T.contactLine)}</p>
        <div class="chips">${S.whatsapp ? `<button class="chip" data-url="https://wa.me/${esc(S.whatsapp.replace(/\D/g, ""))}?text=${esc(encodeURIComponent("Hi! About " + P.name + ": "))}">WhatsApp</button>` : ""}<button class="chip" data-url="${esc(mailUri(S, P.name))}">E-mail</button><button class="chip" data-url="${esc(S.website)}">Website</button></div></div></div>
      <div class="card made"><div class="eyebrow">How these apps are made</div><div class="body">
        <div class="top"><div class="spark">✳</div><div><div style="font-size:15px;font-weight:600">Built with Claude, by a person</div><div class="muted" style="font-size:12px;line-height:17px">Designed, checked and tested by ${esc(S.name)}</div></div></div>
        <p class="soft" style="font-size:13px;line-height:19px;margin:12px 0 2px">${esc(T.madeWithAi)}</p>
        ${openSource ? `<div class="point"><span class="g">{ }</span><div><div class="pt">Open source</div><div class="pd">${esc(openSource)}</div></div></div>` : ""}
        <div class="point"><span class="g">⚑</span><div><div class="pt">Found a bug?</div><div class="pd">${esc(T.bugLine)}</div></div></div>
        <div class="chips" style="margin-top:12px"><button class="chip hi" data-url="${esc(contactUri(S, "Bug in " + P.name + ": "))}">Report a bug →</button>${S.openSourceUrl && !business ? `<button class="chip" data-url="${esc(S.openSourceUrl)}">See the code</button>` : ""}</div>
      </div></div>
      ${changelog.length ? fold("changelog", d.images.section_changelog, "Changelog", `Version ${esc(changelog[0].version)} · what's new`, changelog.map(r => `<div class="release">
        <div style="display:flex;align-items:center;gap:10px"><span class="pill">v${esc(r.version)}</span><div><div style="font-size:15px;font-weight:600">${esc(r.credit)}</div><div class="mono dim" style="font-size:10px">${esc(r.date)}</div></div></div>
        <div style="margin-top:8px">${(r.items || []).map(i => `<div class="soft" style="display:flex;padding:3px 0 0 4px;font-size:13px;line-height:18px"><span style="color:var(--accent);width:14px;flex:none">•</span><span>${esc(i)}</span></div>`).join("")}</div></div>`).join("")) : ""}
      ${groups.length ? fold("licences", d.images.section_licences, "Licences", esc((P.licences && P.licences.summary) || "Open-source libraries in this app"), groups.map((g, gi) => `<div class="group">
        <p class="muted" style="font-size:12px;line-height:17px;margin-bottom:10px">${gi === 0 ? heading + " " : ""}${esc(g.intro)}</p>
        ${(g.libraries || []).map(l => `<div class="lib"><div><div class="soft" style="font-size:13px;line-height:17px">${esc(l.name)}</div><div class="dim" style="font-size:11px">${esc(l.by)}</div></div><div class="mono muted" style="font-size:10px">${esc(l.version)}</div></div>`).join("")}
        ${(g.links || []).length ? `<div class="chips" style="margin-top:10px">${g.links.map(l => l.text ? `<button class="chip" data-licence="${esc(l.text)}" data-title="${esc(l.title)}">${esc(l.label)}</button>` : `<button class="chip" data-url="${esc(l.url)}">${esc(l.label)}</button>`).join("")}</div>` : ""}</div>`).join("")
        + (T.licenceFootnote && !business ? `<p class="dim" style="font-size:11px;line-height:15px;margin-top:10px">${esc(T.licenceFootnote)}</p>` : "")) : ""}
    </div>
    <button class="bottombar" data-url="${esc(S.customAppUrl || contactUri(S, "I need a custom app"))}"><span>Need help with a custom app?</span><b>Tap here →</b></button>
    <div class="scrim"><div class="dialog" role="dialog" aria-modal="true"></div></div>
    <div class="toast" role="status"></div>`;

    root.innerHTML = html;
    const scrim = root.querySelector(".scrim"), dialog = scrim.firstElementChild, toastEl = root.querySelector(".toast");
    const toast = t => { toastEl.textContent = t; toastEl.classList.add("show"); clearTimeout(toastEl._t); toastEl._t = setTimeout(() => toastEl.classList.remove("show"), 1800); };
    const show = h => { dialog.innerHTML = h; scrim.classList.add("show"); const b = dialog.querySelector("button"); if (b) b.focus(); };
    const close = () => scrim.classList.remove("show");
    const open = url => { if (!url) return; (o.openUrl || (u => window.open(u, "_blank", "noopener")))(url); };

    root.addEventListener("keydown", e => { if (e.key === "Escape" && scrim.classList.contains("show")) { close(); e.stopPropagation(); } });
    root.addEventListener("click", async e => {
      const t = e.target;
      if (t === scrim || t.closest("[data-close]")) { close(); }
      const head = t.closest("button.head");
      if (head) {
        const card = head.parentElement, was = card.classList.contains("open");
        root.querySelectorAll(".card.open").forEach(x => { x.classList.remove("open"); x.querySelector(".head").setAttribute("aria-expanded", "false"); });
        if (!was) { card.classList.add("open"); head.setAttribute("aria-expanded", "true"); }
        return;
      }
      const love = t.closest(".love");
      if (love) {
        const on = !love.classList.contains("on");
        love.classList.toggle("on", on);
        love.querySelector(".star").textContent = on ? "★" : "☆";
        love.querySelector(".lt").textContent = on ? "Thanks, good to know!" : "I love this app";
        if (on) toast("Thanks, good to know!");
        return;
      }
      if (t.closest(".donate")) {
        show(`<h3>Donate</h3><div style="display:flex;flex-direction:column;align-items:center;text-align:center">
          ${notesFan(150, 100, o.colors.shadow)}
          <p class="soft" style="font-size:14px;line-height:20px;margin:14px 0 16px">${esc(T.donateIntro)}</p>
          <img src="${img(d.images.payshap_logo)}" style="width:200px;border-radius:10px" alt="PayShap">
          <div class="mono muted" style="font-size:10px;letter-spacing:1.2px;margin:12px 0 4px">ShapID</div>
          <button class="shap" data-copy="${esc(S.payshapId)}"><span class="mono" style="font-size:16px;font-weight:600">${esc(S.payshapId)}</span><span style="color:var(--accent);font-size:12px">Copy</span></button>
          <button class="action-btn" style="margin-top:18px" data-url="${esc(mailUri(S, "Bank details for a donation"))}"><span style="font-size:12px">✉</span>Request bank details</button>
        </div><div class="actions"><button class="close" data-close>Close</button></div>`);
        return;
      }
      const copy = t.closest("[data-copy]");
      if (copy) {
        try { await navigator.clipboard.writeText(copy.dataset.copy); toast("ShapID copied"); }
        catch (_) { toast("Copy didn't work: " + copy.dataset.copy); }
        return;
      }
      const tile = t.closest("[data-app]");
      if (tile) {
        const a = d.apps.find(x => x.slug === tile.dataset.app);
        const tag = [a.platforms, a.paid ? "Paid, for businesses" : "Free"].filter(Boolean).join(" · ");
        const action = a.url ? "Open" : a.paid ? "Ask about it" : "Ask for it";
        const target = a.url || contactUri(S, a.paid ? `I'd like to know more about ${a.name}` : `I'd like to try ${a.name}`);
        show(`<div style="display:flex;justify-content:center;margin-bottom:12px">${appIcon(a, 56)}</div>
          <div style="text-align:center;font-size:22px">${esc(a.name)}</div><div style="text-align:center;font-size:13px;color:var(--accent);margin:2px 0 14px">${esc(a.line)}</div>
          <div class="soft" style="font-size:14px;line-height:20px">${esc(a.about || a.line)}</div>
          ${tag ? `<div class="mono muted" style="font-size:11px;margin-top:12px">${esc(tag)}</div>` : ""}
          <div class="actions"><button class="close" data-close>Close</button><button data-close data-url="${esc(target)}">${action}</button></div>`);
        return;
      }
      const lic = t.closest("[data-licence]");
      if (lic) {
        show(`<h3>${esc(lic.dataset.title)}</h3><pre>Loading…</pre><div class="actions"><button class="close" data-close>Close</button></div>`);
        try { const r = await fetch(new URL(lic.dataset.licence, base)); dialog.querySelector("pre").textContent = await r.text(); }
        catch (_) { dialog.querySelector("pre").textContent = "The licence text couldn't be loaded."; }
        return;
      }
      const link = t.closest("[data-url]");
      if (link) open(link.dataset.url);
    });
  }

  async function mount(el, opts) {
    const o = Object.assign({}, opts || {});
    o.bundle = new URL(o.bundle || "bundle/", SCRIPT_BASE || location.href).href;
    if (!o.bundle.endsWith("/")) o.bundle += "/";
    const data = o.data || await (await fetch(new URL("about.json", o.bundle))).json();
    const host = el.shadowRoot ? el : el;
    const shadow = host.shadowRoot || host.attachShadow({ mode: "open" });
    o.colors = palette(o.theme || themeFrom(el));
    shadow.innerHTML = `<style>${CSS}</style><div class="root"></div>`;
    const root = shadow.querySelector(".root");
    Object.entries(o.colors).forEach(([k, v]) => root.style.setProperty("--" + k, v));
    render(root, data, o);
    return { root, close: o.onClose };
  }

  async function open(opts) {
    const o = Object.assign({}, opts || {});
    const theme = o.theme || themeFrom(document.body);
    const overlay = document.createElement("div");
    overlay.setAttribute("role", "dialog");
    overlay.setAttribute("aria-label", "About");
    document.body.appendChild(overlay);
    const shadowHost = document.createElement("div");
    overlay.attachShadow({ mode: "open" }).innerHTML = `<style>${CSS} .overlay{background:${theme.background}}</style><div class="overlay"><div class="topbar"><button class="x" aria-label="Close">←</button><span class="title">About</span></div><div class="host"></div></div>`;
    const sr = overlay.shadowRoot;
    const prevOverflow = document.documentElement.style.overflow;
    document.documentElement.style.overflow = "hidden";
    const pal = palette(theme);
    const wrap = sr.querySelector(".overlay");
    wrap.style.setProperty("--background", pal.background); wrap.style.setProperty("--text", pal.text); wrap.style.setProperty("--line", pal.line);
    sr.querySelector(".host").appendChild(shadowHost);
    const doClose = () => { overlay.remove(); document.documentElement.style.overflow = prevOverflow; removeEventListener("keydown", onKey); if (o.onClose) o.onClose(); };
    const onKey = e => { if (e.key === "Escape" && !e.defaultPrevented && !shadowHost.shadowRoot.querySelector(".scrim.show")) doClose(); };
    addEventListener("keydown", onKey);
    sr.querySelector(".x").onclick = doClose;
    await mount(shadowHost, Object.assign({}, o, { theme }));
    return { close: doClose };
  }

  window.AboutKit = { mount, open, palette, version: "1" };
})();
