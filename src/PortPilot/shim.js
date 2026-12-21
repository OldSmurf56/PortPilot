// PortPilot host bridge: gives the page the same `claude.use("desktop")` API it uses as a
// Claude desktop artifact, implemented by PortPilot.exe over WebView2 messages.
(() => {
  const wv = window.chrome && window.chrome.webview;
  if (!wv) return;

  let seq = 0;
  const pending = new Map();
  const procs = new Map();
  const clicks = new Map();
  const hotkeys = new Map();

  const call = (op, ...args) =>
    new Promise((resolve, reject) => {
      const id = ++seq;
      pending.set(id, { resolve, reject });
      wv.postMessage(JSON.stringify({ id, op, args }));
    });

  wv.addEventListener("message", (e) => {
    let m;
    try { m = typeof e.data === "string" ? JSON.parse(e.data) : e.data; } catch { return; }
    if (m.id && pending.has(m.id)) {
      const p = pending.get(m.id);
      pending.delete(m.id);
      if (m.ok) p.resolve(m.result); else p.reject(new Error(m.error || "EIO"));
      return;
    }
    if (m.ev === "proc") {
      const pr = procs.get(m.pid);
      if (!pr) return;
      pr._emit(m.type, m.data);
      if (m.type === "exit") procs.delete(m.pid);
    } else if (m.ev === "click") {
      const f = clicks.get(m.cid);
      if (f) try { f({}); } catch (err) { console.error(err); }
    } else if (m.ev === "hotkey") {
      const f = hotkeys.get(m.acc);
      if (f) try { f(); } catch (err) { console.error(err); }
    }
  });

  const toB64 = (u8) => {
    let s = "";
    for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000));
    return btoa(s);
  };
  const fromB64 = (b) => {
    const s = atob(b);
    const a = new Uint8Array(s.length);
    for (let i = 0; i < s.length; i++) a[i] = s.charCodeAt(i);
    return a;
  };
  const payload = (d, enc) =>
    typeof d === "string" ? (enc === "base64" ? [d, "b64"] : [d, "utf8"]) : [toB64(d instanceof Uint8Array ? d : new Uint8Array(d)), "b64"];

  let cidSeq = 0;
  const prep = (items) =>
    (items || []).map((it) => {
      const o = { label: it.label || "", type: it.type || "normal", checked: !!it.checked, enabled: it.enabled !== false };
      if (typeof it.click === "function") { o.cid = ++cidSeq; clicks.set(o.cid, it.click); }
      if (it.href) o.href = it.href;
      if (it.submenu) o.submenu = prep(it.submenu);
      return o;
    });

  let pidSeq = 0;
  function spawn(cmd, args = [], opts = {}) {
    const id = ++pidSeq;
    const L = { stdout: [], stderr: [], exit: [], close: [], error: [] };
    const pr = {
      pid: null,
      stdout: { on: (ev, f) => { if (ev === "data") L.stdout.push(f); } },
      stderr: { on: (ev, f) => { if (ev === "data") L.stderr.push(f); } },
      stdin: { write: (d) => call("cp.write", id, String(d)), end: () => call("cp.end", id) },
      on: (ev, f) => { (L[ev] || (L[ev] = [])).push(f); },
      kill: () => call("cp.kill", id),
      _emit(type, d) {
        if (type === "stdout" || type === "stderr") L[type].forEach((f) => f(d));
        else if (type === "exit") { L.exit.forEach((f) => f(d, null)); L.close.forEach((f) => f(d, null)); }
        else if (type === "error") L.error.forEach((f) => f(new Error(d)));
      },
    };
    procs.set(id, pr);
    pr.pid = call("cp.spawn", id, String(cmd), (args || []).map(String), opts || {}).catch((e) => {
      pr._emit("error", e.message);
      procs.delete(id);
      return null;
    });
    return pr;
  }

  const all = { "full-access": "granted", notifications: "granted", "menu-bar": "granted", shortcuts: "granted", overlay: "granted" };
  const desktop = {
    install: { state: async () => "installed", request: async () => "installed" },
    permissions: { state: async (n) => (n ? "granted" : { ...all }), request: async () => ({ ...all }), manage: async () => {} },
    window: {
      setOptions: (o) => call("win.setOptions", o || {}),
      getOptions: async () => ({ options: {}, applied: {} }),
      place: (p) => call("win.place", p || {}),
      show: () => call("win.show"),
      hide: () => call("win.hide"),
      getBounds: () => call("win.getBounds"),
      setBounds: (b) => call("win.setBounds", b || {}),
      print: async () => { window.print(); return true; },
      setIgnoreMouseEvents: async () => {},
      setVisibleOnAllWorkspaces: async () => {},
    },
    Menu: { setApplicationMenu: async () => {}, popup: (t) => call("menu.popup", prep(t)) },
    app: { dock: { setIcon: async () => ({ written: false }), setBadge: async () => false, setProgress: async () => false, setMenu: async () => false } },
    fs: {
      readFile: async (p, enc) => {
        const r = await call("fs.readFile", p, enc === "utf8" ? "utf8" : "b64");
        return enc === "utf8" || enc === "base64" ? r : fromB64(r);
      },
      writeFile: (p, d, enc) => call("fs.writeFile", p, ...payload(d, enc)),
      appendFile: (p, d, enc) => call("fs.appendFile", p, ...payload(d, enc)),
      readdir: (p) => call("fs.readdir", p),
      stat: (p) => call("fs.stat", p),
      lstat: (p) => call("fs.stat", p),
      exists: (p) => call("fs.exists", p),
      mkdir: (p, o) => call("fs.mkdir", p, o || {}),
      rm: (p, o) => call("fs.rm", p, o || {}),
      rmdir: (p) => call("fs.rm", p, {}),
      rename: (a, b) => call("fs.rename", a, b),
      copyFile: (a, b) => call("fs.copyFile", a, b),
      realpath: async (p) => p,
    },
    childProcess: { exec: (c, o) => call("cp.exec", String(c), o || {}), spawn },
    pty: { spawn: () => { throw new Error("ENOSYS: no terminal in PortPilot"); } },
    os: {
      platform: async () => "win32",
      arch: async () => "x64",
      homedir: () => call("os.homedir"),
      info: () => call("os.info"),
    },
    shell: {
      openPath: (p) => call("shell.openPath", p),
      showItemInFolder: (p) => call("shell.showItemInFolder", p),
      trashItem: (p) => call("shell.trashItem", p),
    },
    screen: { getCursorScreenPoint: async () => ({ x: 0, y: 0 }), getAllDisplays: async () => [] },
    globalShortcut: {
      register: async (acc, f) => { const ok = await call("hotkey.register", acc); if (ok) hotkeys.set(acc, f); return ok; },
      unregister: async (acc) => { hotkeys.delete(acc); await call("hotkey.unregister", acc); },
      unregisterAll: async () => { for (const a of [...hotkeys.keys()]) { hotkeys.delete(a); await call("hotkey.unregister", a); } },
    },
    notification: { show: (o) => call("notify", String((o && o.body) || "").slice(0, 300)) },
    tray: { set: (o) => call("tray.set", { toolTip: o.toolTip || o.title || "", menu: prep(o.menu) }).then(() => true), remove: async () => {} },
  };

  window.claude = { use: async (name) => (name === "desktop" ? desktop : null) };
  window.close = () => { call("win.hide"); };
})();
