/* Выбор сборки SS14: список сборок, встроенный проводник для добавления, переключение. */
"use strict";

const UIBuilds = (() => {
    let host = null;
    let builds = [], active = null;
    let fsCur = null;
    const $ = id => document.getElementById(id);
    const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

    async function call(url, body) {
        const r = await fetch(url, body ? { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) } : undefined);
        const j = await r.json();
        if (!r.ok || j.error) throw new Error(j.error || r.statusText);
        return j;
    }
    const same = (a, b) => a && b && a.replace(/[\\/]+$/, "").toLowerCase() === b.replace(/[\\/]+$/, "").toLowerCase();

    async function reload() {
        const j = await call("/api/builds");
        builds = j.builds; active = j.active;
        const sel = $("buildSel");
        sel.innerHTML = "";
        if (!builds.length) { const o = document.createElement("option"); o.textContent = "— не выбрана —"; o.value = ""; sel.appendChild(o); }
        for (const b of builds) {
            const o = document.createElement("option");
            o.value = b.path; o.textContent = b.name; o.title = b.path;
            sel.appendChild(o);
        }
        sel.value = builds.find(b => same(b.path, active)) ? builds.find(b => same(b.path, active)).path : "";
        renderList();
    }

    function renderList() {
        const list = $("buildList");
        list.innerHTML = "";
        if (!builds.length) { list.innerHTML = '<div class="dim pad">Сборок пока нет — добавьте папку ниже.</div>'; return; }
        for (const b of builds) {
            const isActive = same(b.path, active);
            const row = document.createElement("div");
            row.className = "build-row" + (isActive ? " active" : "");
            row.innerHTML = `<div class="bmain"><b>${esc(b.name)}</b>${isActive ? ' <span class="tag">активна</span>' : ""}<div class="dim mono">${esc(b.path)}</div></div>
                <label class="bprefix">папка проекта <input value="${esc(b.prefix)}" size="10"></label>
                <button type="button" class="bsel" ${isActive ? "disabled" : ""}>Выбрать</button>
                <button type="button" class="bdel" title="Убрать из списка (файлы не удаляются)">✕</button>`;
            row.querySelector(".bsel").onclick = () => select(b.path);
            row.querySelector(".bdel").onclick = async () => {
                if (!confirm(`Убрать сборку «${b.name}» из списка? Файлы на диске не трогаются.`)) return;
                await guard(() => call("/api/builds/remove", { path: b.path }));
                await reload(); await host.onBuildChanged();
            };
            row.querySelector(".bprefix input").onchange = async e => {
                await guard(() => call("/api/builds/update", { path: b.path, prefix: e.target.value.trim() }));
                await reload(); if (isActive) await host.onBuildChanged(true);
            };
            list.appendChild(row);
        }
    }

    async function guard(fn) {
        $("buildErr").textContent = "";
        try { return await fn(); } catch (e) { $("buildErr").textContent = e.message; host.toast(e.message); throw e; }
    }

    async function select(path) {
        await guard(() => call("/api/builds/select", { path }));
        await reload();
        await host.onBuildChanged();
    }

    // --- проводник ---
    async function browse(path) {
        let j;
        try { j = await call("/api/fs?path=" + encodeURIComponent(path || "")); } catch (e) { $("fsDetect").textContent = e.message; return; }
        fsCur = j;
        $("fsPath").value = j.path;
        const roots = $("fsRoots");
        if (!roots.childElementCount) for (const r of j.roots) { const o = document.createElement("option"); o.value = o.textContent = r; roots.appendChild(o); }
        const ul = $("fsList");
        ul.innerHTML = "";
        if (j.error) ul.innerHTML = `<li class="err">${esc(j.error)}</li>`;
        for (const d of j.dirs) {
            const li = document.createElement("li");
            li.innerHTML = (d.build ? '<span class="tag ss14">SS14</span> ' : "📁 ") + esc(d.name);
            li.title = d.path;
            li.onclick = () => browse(d.path);
            ul.appendChild(li);
        }
        if (!j.dirs.length && !j.error) ul.innerHTML = '<li class="dim">пустая папка</li>';
        await detect(j.path);
    }
    async function detect(path) {
        const d = await call("/api/detect?path=" + encodeURIComponent(path)).catch(e => ({ ok: false, reason: e.message }));
        $("addBuild").disabled = !d.ok;
        if (!d.ok) { $("fsDetect").textContent = "Эта папка не сборка SS14 (" + d.reason + "). Откройте папку репозитория."; return; }
        $("fsDetect").innerHTML = "✔ Сборка SS14 найдена" + (d.hasRobust ? "" : ' <span class="warn">(папка RobustToolbox пустая — выполните git submodule update, иначе сборка не соберётся)</span>');
        $("newBuildName").value = d.name;
        $("newBuildPrefix").value = d.suggested;
        const dl = $("prefixList"); dl.innerHTML = "";
        for (const p of d.prefixes) { const o = document.createElement("option"); o.value = p; dl.appendChild(o); }
    }

    function open() {
        $("buildErr").textContent = "";
        renderList();
        $("buildsDlg").showModal();
        browse(fsCur ? fsCur.path : "");
    }

    function init(h) {
        host = h;
        $("btnBuilds").onclick = open;
        $("buildSel").onchange = e => { if (e.target.value) select(e.target.value); };
        $("fsUp").onclick = () => fsCur && fsCur.parent && browse(fsCur.parent);
        $("fsHome").onclick = () => browse(fsCur ? fsCur.home : "");
        $("fsRoots").onchange = e => browse(e.target.value);
        $("fsPath").addEventListener("keydown", e => { if (e.key === "Enter") { e.preventDefault(); browse($("fsPath").value); } });
        $("addBuild").onclick = async () => {
            await guard(() => call("/api/builds/add", { path: $("fsPath").value, name: $("newBuildName").value, prefix: $("newBuildPrefix").value }));
            await reload();
            await host.onBuildChanged();
            host.toast("Сборка добавлена и выбрана");
            $("buildsDlg").close();
        };
        return reload();
    }
    return { init, open, reload };
})();
