// Captions: commentator lines (typed or spoken on the dashboard) translated for every requested language.
// (Auto commentary from arena-style game events is still here for games that send kill/capture events.)
// - Korean, Japanese, Spanish, Chinese and English are built in (no internet, no API key needed).
// - Any other language uses the Claude API when ANTHROPIC_API_KEY is set in bridge/.env.
// A caption is sent at once with whatever is ready, then sent again (same id, "update": true) when more
// translations arrive, so pages never wait on the network.

const BUILTIN = ["en", "ko", "ja", "es", "zh"];
const NAMES = { ko: "Korean", ja: "Japanese", zh: "Chinese", es: "Spanish", en: "English", fr: "French", de: "German", pt: "Portuguese",
  vi: "Vietnamese", th: "Thai", id: "Indonesian", hi: "Hindi", ar: "Arabic", ru: "Russian", it: "Italian", tr: "Turkish" };
const TPL = {
  en: { kill: "{a} takes down {b}!", multi: "{a} is on fire, {n} in a row!", capture: "{t} capture the Core, plus two!", contest: "The Core is contested, both teams are in!", win: "{t} win the match, {s}!", draw: "It's a draw, {s}!", start: "New match, here we go!" },
  ko: { kill: "{a}, {b} 처치!", multi: "{a}, {n}연속 처치! 멈추지 않습니다!", capture: "{t}, 코어 점령! 2점 추가!", contest: "코어에서 양 팀이 맞붙습니다!", win: "{t}, {s}로 경기 승리!", draw: "{s}, 무승부입니다!", start: "새 경기, 시작합니다!" },
  ja: { kill: "{a}が{b}を撃破！", multi: "{a}、{n}連続キル！止まらない！", capture: "{t}がコアを制圧、2ポイント追加！", contest: "コアで両チームが激突！", win: "{t}が{s}で勝利！", draw: "{s}で引き分け！", start: "新しい試合、スタート！" },
  es: { kill: "¡{a} derriba a {b}!", multi: "¡{a} está imparable, {n} seguidas!", capture: "¡{t} captura el Núcleo, dos puntos más!", contest: "¡El Núcleo está en disputa, entran los dos equipos!", win: "¡{t} gana la partida, {s}!", draw: "¡Empate, {s}!", start: "¡Nueva partida, vamos allá!" },
  zh: { kill: "{a} 击倒了 {b}！", multi: "{a} 连续击杀 {n} 人，势不可挡！", capture: "{t} 占领核心，再得两分！", contest: "核心争夺战，双方都进场了！", win: "{t} 以 {s} 赢下比赛！", draw: "{s}，平局！", start: "新比赛，开始了！" },
};
const NEED = { kill: ["{a}", "{b}"], multi: ["{a}", "{n}"], capture: ["{t}"], contest: [], win: ["{t}", "{s}"], draw: ["{s}"], start: [] };
// Quick lines on the dashboard come with built-in translations
const QUICK = [
  { en: "What a view out on the open sea!", ko: "탁 트인 바다 풍경, 정말 멋지네요!", ja: "広い海の眺め、最高だ！", es: "¡Qué vista en mar abierto!", zh: "这片大海的景色太美了！" },
  { en: "The AI director just switched cameras for us.", ko: "AI 디렉터가 방금 카메라를 바꿔줬어요.", ja: "AIディレクターがカメラを切り替えてくれた。", es: "El director con IA acaba de cambiar de cámara.", zh: "AI导播刚刚帮我们切换了镜头。" },
  { en: "Who's ready to set sail, chat?", ko: "채팅 여러분, 출항할 준비 됐나요?", ja: "チャットのみんな、出航の準備はいい？", es: "Chat, ¿listos para zarpar?", zh: "弹幕的朋友们，准备好起航了吗？" },
  { en: "Thanks for watching, don't forget to follow!", ko: "시청해 주셔서 감사해요, 팔로우 잊지 마세요!", ja: "見てくれてありがとう、フォローも忘れずに！", es: "¡Gracias por ver, no olviden seguir el canal!", zh: "感谢观看，别忘了关注哦！" },
];

let io = null, seq = 0, cur = null, lastAuto = 0, lastSay = 0;
const tplPending = new Map();   // lang -> Promise
const lineCache = new Map();    // "lang\ntext" -> translation

const API_KEY = () => process.env.ANTHROPIC_API_KEY || "";
const MODEL = () => process.env.ANTHROPIC_MODEL || "claude-haiku-5-5";

function init(hooks) { io = hooks; }
function engine() { return { engine: API_KEY() ? "claude" : "offline", model: API_KEY() ? MODEL() : null, builtin: BUILTIN }; }
function current() { return cur && Date.now() - cur.t < 8000 ? wire(cur, false) : null; }
const wire = (cap, update) => ({ ...cap, update: !!update, pending: [...cap._pending], _pending: undefined, key: undefined, vars: undefined });
const fill = (lang, key, vars) => TPL[lang] && TPL[lang][key] ? TPL[lang][key].replace(/\{(a|b|t|n|s)\}/g, (_, k) => String(vars[k] ?? "")) : null;
const langList = (codes) => codes.map((c) => `${c} (${NAMES[c] || c})`).join(", ");

function emit(cap, update) {
  cur = cap;
  io.broadcast(wire(cap, update));
}

// ---------------- auto commentary from game events ----------------
function onEvent(ev) {
  const d = ev.data || {}, now = Date.now();
  if (cur && cur.kind === "commentator" && now - lastSay < 3500) return; // never talk over the commentator
  let key, vars = {}, pri = 1;
  switch (ev.name) {
    case "kill":
      if ((d.streak || 0) >= 2) { key = "multi"; vars = { a: io.playerName(d.killer), n: d.streak }; pri = 2; }
      else { key = "kill"; vars = { a: io.playerName(d.killer), b: io.playerName(d.victim) }; }
      break;
    case "capture": key = "capture"; vars = { t: io.teamName(d.team) }; pri = 3; break;
    case "contest": key = "contest"; break;
    case "match_end": key = d.winner ? "win" : "draw"; vars = { t: d.winner ? io.teamName(d.winner) : "", s: d.score || "" }; pri = 4; break;
    case "match_start": key = "start"; pri = 3; break;
    default: return;
  }
  if (pri < 2 && now - lastAuto < 2600) return;
  if (cur && cur.kind === "auto" && cur.pri > pri && now - cur.t < 2500) return;
  lastAuto = now;
  const cap = { type: "caption", id: ++seq, kind: "auto", pri, t: now, eventT: ev.srvT || now, source: "en", text: fill("en", key, vars), translations: {}, latencyMs: 0, key, vars, _pending: new Set() };
  const langs = io.langs();
  for (const l of langs) { const s = fill(l, key, vars); if (s) cap.translations[l] = s; }
  const missing = langs.filter((l) => !cap.translations[l]);
  if (missing.length && API_KEY()) missing.forEach((l) => cap._pending.add(l));
  emit(cap);
  if (cap._pending.size) fillTemplates([...cap._pending], cap);
}
async function fillTemplates(langs, cap) {
  await Promise.all(langs.map(ensureTemplates));
  for (const l of langs) { const s = fill(l, cap.key, cap.vars); if (s) cap.translations[l] = s; cap._pending.delete(l); }
  if (cur === cap || Date.now() - cap.t < 8000) emit(cap, true);
}
// one Claude call per new language: translate the whole template set, then reuse it for every event
function ensureTemplates(lang) {
  if (TPL[lang] || !API_KEY()) return Promise.resolve();
  if (tplPending.has(lang)) return tplPending.get(lang);
  const p = (async () => {
    const prompt = `Translate these esports commentary templates for a VR arena match into ${langList([lang])}.
Keep the placeholders exactly as written: {a} and {b} are player names, {t} is a team name, {n} is a number, {s} is a score like 12–9. Write short, energetic caster lines.
${Object.entries(TPL.en).map(([k, v]) => `${k}: "${v}"`).join("\n")}
Reply with only JSON like {"kill": "...", "multi": "...", "capture": "...", "contest": "...", "win": "...", "draw": "...", "start": "..."}`;
    try {
      const o = await askClaude(prompt);
      if (o && Object.keys(NEED).every((k) => typeof o[k] === "string" && NEED[k].every((ph) => o[k].includes(ph)))) TPL[lang] = o;
      else console.warn(`[captions] templates for ${lang} came back incomplete`);
    } catch (e) { console.warn(`[captions] template translation for ${lang} failed: ${e.message}`); }
    tplPending.delete(lang);
  })();
  tplPending.set(lang, p);
  return p;
}

// ---------------- commentator lines ----------------
async function say(text) {
  const now = Date.now(); lastSay = now;
  const langs = io.langs();
  const quick = QUICK.find((q) => q.en.toLowerCase() === text.toLowerCase());
  const cap = { type: "caption", id: ++seq, kind: "commentator", pri: 5, t: now, eventT: now, source: quick ? "en" : null, text, translations: {}, latencyMs: null, _pending: new Set() };
  for (const l of langs) {
    if (quick && quick[l]) cap.translations[l] = quick[l];
    else if (lineCache.has(l + "\n" + text)) cap.translations[l] = lineCache.get(l + "\n" + text);
  }
  const missing = langs.filter((l) => !cap.translations[l]);
  if (!missing.length || !API_KEY()) { cap.latencyMs = 0; cap.offline = missing.length > 0; emit(cap); return; }
  missing.forEach((l) => cap._pending.add(l));
  emit(cap);
  await translateInto(cap, missing);
}
async function translateInto(cap, langs) {
  const t0 = Date.now();
  try {
    const prompt = `You translate live captions for a commentator on a live stream of a VR game. Detect the language of the line, then translate it into each target language as short, natural subtitles a native gamer would read. Keep names of people, ships and places unchanged. If the line is already in a target language, return it unchanged for that language.
Target languages: ${langList(langs)}
Line: """${cap.text}"""
Reply with only JSON in this shape: {"source": "<ISO 639-1 code of the line>", "t": {"<code>": "<translation>"}}`;
    const o = await askClaude(prompt);
    if (o && o.t) {
      cap.source = cap.source || o.source || null;
      for (const l of langs) if (typeof o.t[l] === "string") { cap.translations[l] = o.t[l]; lineCache.set(l + "\n" + cap.text, o.t[l]); }
    }
  } catch (e) { console.warn(`[captions] translation failed: ${e.message}`); cap.error = "Translation failed. Check the API key and internet connection."; }
  langs.forEach((l) => cap._pending.delete(l));
  cap.latencyMs = Date.now() - t0;
  emit(cap, true);
}

// a page picked a new language: translate the caption on screen right away
function onLangsAdded(langs) {
  const c = cur && Date.now() - cur.t < 8000 ? cur : null; if (!c) return;
  const missing = langs.filter((l) => !c.translations[l]);
  if (!missing.length) return;
  if (c.kind === "auto") {
    const ready = missing.filter((l) => TPL[l]);
    ready.forEach((l) => (c.translations[l] = fill(l, c.key, c.vars)));
    const rest = missing.filter((l) => !TPL[l]);
    if (rest.length && API_KEY()) { rest.forEach((l) => c._pending.add(l)); fillTemplates(rest, c); }
    if (ready.length || (rest.length && API_KEY())) emit(c, true);
  } else if (API_KEY()) { missing.forEach((l) => c._pending.add(l)); emit(c, true); translateInto(c, missing); }
}

// ---------------- Claude Messages API ----------------
async function askClaude(prompt) {
  const res = await fetch("https://api.anthropic.com/v1/messages", {
    method: "POST",
    headers: { "x-api-key": API_KEY(), "anthropic-version": "2023-06-01", "content-type": "application/json" },
    body: JSON.stringify({ model: MODEL(), max_tokens: 1024, messages: [{ role: "user", content: prompt }] }),
  });
  if (!res.ok) throw new Error(`API ${res.status}: ${(await res.text()).slice(0, 200)}`);
  const j = await res.json();
  const text = (j.content || []).map((c) => c.text || "").join("");
  const a = text.indexOf("{"), b = text.lastIndexOf("}");
  if (a < 0 || b < a) throw new Error("reply had no JSON");
  return JSON.parse(text.slice(a, b + 1));
}

module.exports = { init, engine, current, onEvent, say, onLangsAdded, QUICK };
