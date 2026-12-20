"use strict";

const $ = id => document.getElementById(id);
const state = {
  session: null, guildId: null, data: null, active: null, pending: null,
  view: "create", text: null, textError: null, revision: 0, busy: false, createWarning: null
};
const escape = value => String(value ?? "").replace(/[&<>"']/g, ch =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[ch]));
const fmt = value => value == null ? "—" : new Intl.NumberFormat("de-DE").format(value);
const emojiText = emoji => String(emoji).replace(/^<a?:(\w+):\d+>$/, ":$1:");
const show = (id, yes) => { $(id).hidden = !yes; };
const modeName = mode => mode === "buttons" ? "Button Roles" : "Reaction Roles";
const messageKey = m => m ? m.channelId + ":" + m.id : "";
const sameMessage = (a, b) => messageKey(a) === messageKey(b);
const base = () => "/api/guilds/" + encodeURIComponent(state.guildId);
const pathOf = m => base() + "/messages/" + encodeURIComponent(m.channelId) + "/" + encodeURIComponent(m.id);
const discordLink = m => "https://discord.com/channels/" + [state.guildId, m.channelId, m.id].map(encodeURIComponent).join("/");
let toastTimer;
function notify(text, failure = false) {
  $("toast").textContent = text; $("toast").classList.toggle("failure", failure);
  show("toast", true); clearTimeout(toastTimer);
  toastTimer = setTimeout(() => show("toast", false), 6000);
}
function setStatus(online) {
  $("gateway-status").classList.toggle("online", online);
  $("gateway-status").innerHTML = "<i></i>";
  $("gateway-status").append(document.createTextNode(online ? "Bot online" : "Bot verbindet sich"));

}
async function api(url, method = "GET", data = undefined) {
  const options = { method, credentials: "same-origin", cache: "no-store", headers: {} };
  if (method !== "GET") {
    options.headers["X-CSRF-TOKEN"] = state.session?.csrf ?? "";
    if (data !== undefined) {
      options.headers["Content-Type"] = "application/json";
      options.body = JSON.stringify(data);
    }
  }
  const resp = await fetch(url, options);
  let body = null;
  try { body = await resp.json(); } catch {}
  if (resp.status === 401) {
    show("dashboard", false); show("login", true); show("account", false);
    throw new Error("Deine Sitzung ist abgelaufen. Melde dich erneut an.");
  }
  if (!resp.ok) throw new Error(body?.error || (resp.status === 403 ?
    "Keine Berechtigung. Prüfe deine Serverrolle oder melde dich erneut an." :
    resp.status === 503 ? "Der Bot ist noch nicht bereit." : "Die Anfrage ist fehlgeschlagen."));
  return body;
}
function formWork(form, work) {
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (state.busy) return;
    state.busy = true;
    const button = form.querySelector('button[type="submit"]');
    if (button) button.disabled = true;
    try { await work(new FormData(form)); }
    catch (error) { notify(error.message, true); }
    finally { state.busy = false; if (button) button.disabled = false; }
  });
}
function selectOptions(items, placeholder, format) {
  return '<option value="" selected disabled>' + escape(placeholder) + "</option>" +
    items.map(item => "<option value=\"" + escape(item.id) + "\" " +
      (item.disabled ? "disabled" : "") + ">" + escape(format(item)) + "</option>").join("");
}
function roleOptions() {
  return selectOptions(state.data.roles.map(r => ({ ...r, disabled: r.assigned })),
    "Rolle auswählen", r => r.name + (r.assigned ? " (bereits zugeordnet)" : ""));
}
function channelOptions() {
  return selectOptions(state.data.channels, "Textkanal auswählen", c => "# " + c.name);
}
function modeOptions() {
  return '<option value="buttons">Button Roles – echte Zähler</option><option value="reactions">Reaction Roles – Emoji-Reaktionen</option>';
}
function renderAccount(user) {
  const name = user?.name || "Discord-Nutzer";
  $("username").textContent = name;
  $("account").setAttribute("aria-label", "Angemeldet als " + name);
  $("avatar-fallback").textContent = Array.from(name)[0]?.toUpperCase() ?? "?";
  const image = $("avatar-image");
  image.hidden = true;
  show("avatar-fallback", true);
  image.removeAttribute("src");
  // A session without an avatar (or with a failed image) retains the letter fallback.
  if (!user?.avatarUrl) return;
  let url;
  try { url = new URL(user.avatarUrl); } catch { return; }
  if (url.origin !== "https://cdn.discordapp.com" ||
      !/^\/(?:avatars\/\d+\/(?:a_)?[0-9a-f]{32}\.webp|embed\/avatars\/[0-5]\.png)$/.test(url.pathname)) return;
  image.onload = () => { image.hidden = false; show("avatar-fallback", false); };
  image.onerror = () => { image.hidden = true; show("avatar-fallback", true); };
  image.src = url.href;
}
function showLogin(session) {
  show("loading", false); show("login", true); show("dashboard", false); show("account", false);
  show("login-link", Boolean(session?.configured)); show("login-setup", !session?.configured);
  show("login-error", new URLSearchParams(location.search).get("auth") === "failed");
}
async function init() {
  try {
    state.session = await api("/api/session"); setStatus(state.session.online);
    if (!state.session.authenticated) { showLogin(state.session); return; }
    show("loading", false); show("login", false); show("dashboard", true); show("account", true);
    renderAccount(state.session.user);
    await loadGuilds();
  } catch (error) {
    show("loading", false); show("login", true); show("login-link", false);
    show("login-setup", false); show("login-error", true);
    $("login-error").textContent = error.message || "Dashboard nicht erreichbar.";
  }
}
async function loadGuilds() {
  show("guild-content", false); show("library-panel", false); show("guild-empty", true);
  $("guild-empty").textContent = "Server werden geladen …";
  try {
    const guilds = await api("/api/guilds");
    $("guild-select").innerHTML = selectOptions(guilds, "Server auswählen", g => g.name);
    if (!guilds.length) {
      $("guild-empty").innerHTML = "<h2>Keine verwaltbaren Server</h2><p>Du benötigst Administratorrechte auf einem Server, auf dem dieser Bot installiert ist.</p><button class=\"button secondary\" id=\"retry-guilds\">Erneut prüfen</button>";
      $("retry-guilds").addEventListener("click", loadGuilds); return;
    }
    const last = sessionStorage.getItem("botstudio-guild");
    const id = guilds.some(g => g.id === last) ? last : guilds[0].id;
    $("guild-select").value = id;
    await switchGuild(id);
  } catch (error) {
    $("guild-empty").innerHTML = "<h2>Server konnten nicht geladen werden</h2><p>" + escape(error.message) + "</p><button class=\"button secondary\" id=\"retry-guilds\">Erneut versuchen</button>";
    $("retry-guilds").addEventListener("click", loadGuilds);
  }
}
async function switchGuild(id) {
  if (!id) return;
  state.guildId = id; state.active = state.pending = null; state.text = state.textError = null;
  state.createWarning = null;
  state.view = "create"; state.data = null; state.revision++;
  sessionStorage.setItem("botstudio-guild", id);
  show("guild-content", false); show("library-panel", false); show("guild-empty", true);
  $("message-search").value = "";
  $("guild-empty").textContent = "Serverdaten werden geladen …";
  try {
    await loadData();
    if (state.guildId !== id) return;
    if (state.data.messages.length) await openMessage(state.data.messages[0]);
  } catch (error) {
    if (state.guildId !== id) return;
    $("guild-empty").innerHTML = "<h2>Server konnte nicht geladen werden</h2><p>" + escape(error.message) + "</p><button class=\"button secondary\" id=\"retry-server\">Erneut versuchen</button>";
    $("retry-server").addEventListener("click", () => switchGuild(id));
  }
}
async function loadData() {
  const id = state.guildId;
  const data = await api(base());
  if (id !== state.guildId) return;
  state.data = data;
  if (state.active) {
    const known = data.messages.find(m => sameMessage(m, state.active));
    if (known) { state.active = known; if (sameMessage(state.pending, known)) state.pending = null; }
    else if (!state.pending || !sameMessage(state.pending, state.active)) {
      state.pending = { ...state.active, roles: [] }; state.active = state.pending;
    }
  }
  show("guild-empty", false); show("library-panel", true); show("guild-content", true); render();
}
function render() {
  const data = state.data;
  if (!data) return;
  $("guild-breadcrumb").textContent = data.name;
  $("metric-messages").textContent = fmt(data.messages.length);
  $("metric-roles").textContent = fmt(data.messages.reduce((n, m) => n + m.roles.length, 0));
  $("metric-members").textContent = fmt(data.members);
  $("metric-user-members").textContent = fmt(data.userMembers);
  $("metric-bot-members").textContent = fmt(data.botMembers);
  show("member-state", !data.complete || data.userMembers == null || data.botMembers == null);
  renderList(); renderEditor();
}
function renderList() {
  const messages = [...state.data.messages];
  if (state.pending && !messages.some(m => sameMessage(m, state.pending))) messages.push(state.pending);
  const query = $("message-search").value.trim().toLocaleLowerCase("de");
  const visible = query ? messages.filter(m => [m.channel, m.id, modeName(m.mode),
    ...m.roles.flatMap(role => [role.name, role.emoji])].join(" ").toLocaleLowerCase("de").includes(query)) : messages;
  $("list-count").textContent = query ? visible.length + "/" + messages.length : messages.length;
  const list = $("message-list");
  list.replaceChildren();
  if (!visible.length) {
    list.innerHTML = '<div class="empty-list">' + (messages.length ? "Keine passenden Nachrichten gefunden." :
      "Noch keine Rollennachrichten. Erstelle eine neue Nachricht.") + '</div>';
    return;
  }
  for (const m of visible) {
    const button = document.createElement("button"); button.type = "button";
    const selected = state.view === "detail" && sameMessage(m, state.active);
    button.className = "message-card" + (selected ? " selected" : "");
    button.setAttribute("aria-pressed", String(selected));
    button.innerHTML = '<span class="message-channel-icon" aria-hidden="true">#</span><span class="message-info">' +
      '<span class="message-title">' + escape(m.channel) + '</span>' +
      '<span class="message-roles">' + escape(m.roles.length ? m.roles.map(r => r.name).slice(0, 3).join(", ") +
      (m.roles.length > 3 ? " +" + (m.roles.length - 3) : "") : "Keine Zuordnungen") + '</span>' +
      '<span class="message-meta"><span class="tag ' + (m.mode === "buttons" ? "button-mode" : "") + '">' +
      modeName(m.mode) + '</span><span>' + m.roles.length + (m.roles.length === 1 ? ' Rolle' : ' Rollen') + '</span></span></span>';
    button.addEventListener("click", () => { if (!state.busy) { openMessage(m); revealEditor(); } });
    list.append(button);
  }
}
// Match the bot's normalized emoji keys so duplicates are detected before sending.
function createEmojiKey(emoji) {
  const clean = emoji.trim();
  const custom = clean.match(/^<a?:[^:]+:(\d+)>$/);
  return custom ? "custom:" + custom[1] : "unicode:" + clean.replace(/[\uFE0E\uFE0F]/g, "");
}
function createView() {
  const editor = $("editor");
  editor.innerHTML = '<div class="editor-header"><div><h2>Neue Rollennachricht</h2><p>Erstelle eine Nachricht mit einer oder mehreren Rollenzuordnungen.</p></div></div>' +
    '<form id="create-form"><div class="composer-layout"><div class="composer-fields"><div class="form-grid">' +
    '<div class="field"><label for="create-channel">Kanal</label><select class="select" name="channelId" id="create-channel" required>' + channelOptions() + '</select></div>' +
    '<div class="field"><label for="create-mode">Rollenmodus</label><select class="select" name="mode" id="create-mode">' + modeOptions() + '</select></div>' +
    '<div class="field full"><label for="create-text">Nachrichtentext</label><textarea name="text" id="create-text" maxlength="2000" required placeholder="Wähle deine Rollen!"></textarea></div></div>' +
    '<section class="create-assignments"><div class="assignment-heading"><h3 id="create-assignment-title">Buttons und Rollen</h3><span id="create-assignment-count" class="muted"></span></div>' +
    '<div id="create-role-rows"></div><button id="create-role-add" type="button" class="button secondary wide">+ Button hinzufügen</button>' +
    '<small class="assignment-help">Pro Rolle ein eigenes Unicode- oder Discord-Emoji. Maximal 20 Zuordnungen.</small></section></div>' +
    '<aside class="message-preview" aria-label="Nachrichtenvorschau"><div class="preview-header"><h3>Vorschau</h3><small id="preview-mode">Button Roles</small></div>' +
    '<div class="preview-message"><p id="preview-text" class="preview-text placeholder"></p><div id="preview-options" class="preview-options"></div></div>' +
    '<small id="preview-note" class="preview-note"></small></aside></div>' +
    '<div class="form-actions"><button class="button primary" type="submit">Nachricht erstellen →</button></div></form>' +
    (!state.data.roles.some(r => !r.assigned) ? '<p class="notice">Keine freie, vergebbare Rolle. Prüfe Rollen-Hierarchie und Bot-Rechte oder entferne eine bestehende Zuordnung.</p>' : '');

  const rows = $("create-role-rows");
  const free = new Set(state.data.roles.filter(r => !r.assigned).map(r => r.id));
  const limit = Math.min(20, free.size);
  let nextId = 0;
  function updatePreview() {
    const isButton = $("create-mode").value === "buttons";
    const text = $("create-text").value;
    $("preview-text").textContent = text.trim() ? text : "Dein Nachrichtentext";
    $("preview-text").classList.toggle("placeholder", !text.trim());
    $("preview-mode").textContent = isButton ? "Button Roles" : "Reaction Roles";
    $("preview-note").textContent = isButton ? "Die tatsächlichen Rollenzähler erscheinen in Discord." :
      "Discord zeigt die tatsächlichen Reaktionen unter der Nachricht.";
    const preview = $("preview-options");
    preview.replaceChildren();
    for (const row of rows.querySelectorAll(".create-role-row")) {
      const role = state.data.roles.find(r => r.id === row.querySelector("select").value);
      const emoji = row.querySelector("input").value.trim();
      const item = document.createElement("span");
      item.className = "preview-option" + (isButton ? "" : " reaction");
      const label = document.createElement("span");
      label.textContent = isButton ? [emoji ? emojiText(emoji) : "", role?.name ?? "Rolle auswählen"].filter(Boolean).join(" ") :
        (emoji ? emojiText(emoji) : "Emoji");
      item.append(label);
      if (isButton) {
        const count = document.createElement("span");
        count.className = "preview-count"; count.textContent = "· —"; item.append(count);
      } else if (role) item.title = role.name;
      preview.append(item);
    }
    if (isButton) {
      const manage = document.createElement("span");
      manage.className = "preview-option manage";
      manage.textContent = "Meine Rollen verwalten";
      preview.append(manage);
    }
  }
  function syncRows() {
    const currentRows = [...rows.querySelectorAll(".create-role-row")];
    const selects = currentRows.map(row => row.querySelector("select"));
    const selected = new Set(selects.map(select => select.value).filter(Boolean));
    selects.forEach(select => {
      for (const option of select.options) {
        option.disabled = !option.value || !free.has(option.value) ||
          (option.value !== select.value && selected.has(option.value));
      }
    });
    currentRows.forEach(row => row.querySelector("[data-remove-row]").hidden = currentRows.length === 1);
    const buttonMode = $("create-mode").value === "buttons";
    $("create-assignment-title").textContent = buttonMode ? "Buttons und Rollen" : "Reaktionen und Rollen";
    $("create-assignment-count").textContent = currentRows.length + " / 20";
    $("create-role-add").textContent = buttonMode ? "+ Button hinzufügen" : "+ Reaktion hinzufügen";
    $("create-role-add").disabled = currentRows.length >= limit;
    updatePreview();
  }
  function addRow(first = false) {
    if (!first && (state.busy || rows.children.length >= limit)) return;
    const suffix = nextId === 0 ? "" : "-" + nextId;
    nextId++;
    const row = document.createElement("div");
    row.className = "create-role-row";
    row.innerHTML = '<div class="field"><label for="create-role' + suffix + '">Rolle</label><select class="select" name="roleId" id="create-role' + suffix + '" required>' + roleOptions() + '</select></div>' +
      '<div class="field"><label for="create-emoji' + suffix + '">Emoji</label><input name="emoji" id="create-emoji' + suffix + '" maxlength="64" required ' +
      (first ? 'value="✅"' : 'placeholder="🎮"') + '></div><button type="button" class="button subtle small remove-row" data-remove-row>Entfernen</button>';
    rows.append(row);
    row.querySelector("select").addEventListener("change", syncRows);
    row.querySelector("input").addEventListener("input", updatePreview);
    row.querySelector("[data-remove-row]").addEventListener("click", () => {
      if (state.busy || rows.children.length <= 1) return;
      row.remove(); syncRows();
    });
    syncRows();
    if (!first) row.querySelector("select").focus();
  }
  $("create-mode").addEventListener("change", syncRows);
  $("create-text").addEventListener("input", updatePreview);
  $("create-role-add").addEventListener("click", () => addRow());
  addRow(true);

  formWork($("create-form"), async fields => {
    const roles = [...rows.querySelectorAll(".create-role-row")].map(row => ({
      roleId: row.querySelector("select").value,
      emoji: row.querySelector("input").value.trim()
    }));
    if (roles.some(role => !role.roleId || !role.emoji)) throw new Error("Fülle jede Rollenzuordnung aus.");
    if (new Set(roles.map(role => role.roleId)).size !== roles.length)
      throw new Error("Wähle jede Rolle nur einmal aus.");
    if (new Set(roles.map(role => createEmojiKey(role.emoji))).size !== roles.length)
      throw new Error("Verwende ein unterschiedliches Emoji für jede Rolle.");
    const result = await api(base() + "/messages", "POST", {
      channelId: fields.get("channelId"), mode: fields.get("mode"), text: fields.get("text"), roles
    });
    state.pending = { id: result.id, channelId: result.channelId,
      channel: state.data.channels.find(c => c.id === result.channelId)?.name ?? "Textkanal", mode: result.mode, roles: [] };
    state.createWarning = result.warning ? { key: messageKey(state.pending), text: result.warning } : null;
    state.active = state.pending; state.view = "detail";
    await loadData(); await openMessage(state.active);
    notify(result.warning ? "Nachricht teilweise erstellt. Details stehen in der Nachrichtenansicht." :
      "Rollennachricht erstellt.", Boolean(result.warning));
  });
}
function attachView() {
  $("editor").innerHTML = '<div class="editor-header"><div><h2>Vorhandene Nachricht öffnen</h2><p>Nutze eine Nachricht, die dieser Bot erstellt hat.</p></div></div>' +
    '<form id="attach-form"><div class="field"><label for="attach-channel">Kanal</label><select class="select" id="attach-channel" name="channelId" required>' + channelOptions() + '</select></div>' +
    '<div class="field"><label for="attach-id">Nachrichten-ID</label><input id="attach-id" name="id" inputmode="numeric" pattern="[0-9]{1,20}" required placeholder="123456789012345678"></div>' +
    '<div class="field"><label for="attach-mode">Rollenmodus (falls noch keine Zuordnung besteht)</label><select class="select" id="attach-mode" name="mode">' + modeOptions() + '</select></div>' +
    '<div class="form-actions"><button class="button primary" type="submit">Nachricht öffnen</button></div></form>';
  formWork($("attach-form"), async fields => {
    const m = Object.fromEntries(fields);
    const known = state.data.messages.find(g => sameMessage(g, m));
    if (known) { await openMessage(known); return; }
    await api(pathOf(m));
    state.pending = { ...m, channel: state.data.channels.find(c => c.id === m.channelId)?.name ?? "Textkanal", roles: [] };
    await openMessage(state.pending);
  });
}
function detailView() {
  const m = state.active;
  const warning = state.createWarning?.key === messageKey(m) ?
    '<div class="notice create-warning" role="status"><p>' + escape(state.createWarning.text) +
    '</p><button id="dismiss-create-warning" type="button" class="button subtle small">Hinweis schließen</button></div>' : "";
  const raw = m.roles.map(role => '<tr><td><span class="role-name"><span>' +
    escape(emojiText(role.emoji)) + '</span><span>' + escape(role.name) +
    '</span></span></td><td class="role-count">' + fmt(role.count) +
    '</td><td><button class="button danger small" data-role="' + escape(role.id) +
    '" aria-label="Zuordnung ' + escape(role.name) + ' entfernen">Entfernen</button></td></tr>').join("");
  const messageForm = state.text === null ?
    '<p class="muted">' + escape(state.textError ?? "Nachrichtentext wird geladen …") + '</p>' :
    '<form id="edit-form"><div class="field"><label for="edit-text">Nachrichtentext</label><textarea id="edit-text" name="text" maxlength="2000" required>' +
    escape(state.text) + '</textarea></div><div class="form-actions"><button type="submit" class="button secondary">Text speichern</button></div></form>';
  $("editor").innerHTML = '<div class="editor-header"><div><span class="tag ' + (m.mode === "buttons" ? "button-mode" : "") + '">' + modeName(m.mode) +
    '</span><h2># ' + escape(m.channel) + '</h2><p>Nachrichten-ID: ' + escape(m.id) + '</p></div><a class="button secondary small" target="_blank" rel="noopener noreferrer" href="' +
    escape(discordLink(m)) + '">Discord öffnen ↗</a></div>' + warning + '<div class="detail-grid"><div class="detail-copy">' + messageForm + '</div><div class="detail-roles">' +
    '<section class="section"><h3>Verknüpfte Rollen</h3>' +
    (m.roles.length ? '<table class="role-table"><thead><tr><th>Rolle</th><th>Mitglieder</th><th>Aktion</th></tr></thead><tbody>' + raw + '</tbody></table>' :
      '<p class="muted">Noch keine Rollen verknüpft.</p>') + '</section>' +
    '<section class="section"><h3>Weitere Rolle hinzufügen</h3><form id="add-form"><div class="form-grid">' +
    '<div class="field"><label for="add-role">Rolle</label><select class="select" name="roleId" id="add-role" required>' + roleOptions() +
    '</select></div><div class="field"><label for="add-emoji">Emoji</label><input name="emoji" id="add-emoji" maxlength="64" required placeholder="🎮"></div></div>' +
    '<div class="form-actions"><button class="button primary" type="submit"' + (m.mode === "buttons" && m.roles.length >= 20 ? " disabled" : "") +
    '>+ Rolle hinzufügen</button></div></form></section></div></div>';
  if ($("dismiss-create-warning")) $("dismiss-create-warning").addEventListener("click", () => {
    state.createWarning = null; renderEditor();
  });
  if ($("edit-form")) formWork($("edit-form"), async fields => {
    const text = fields.get("text");
    await api(pathOf(m), "PUT", { text }); state.text = text; notify("Nachrichtentext gespeichert.");
  });
  formWork($("add-form"), async fields => {
    await api(pathOf(m) + "/roles", "POST", { ...Object.fromEntries(fields), mode: m.mode });
    await loadData(); notify("Rolle hinzugefügt.");
  });
  for (const button of $("editor").querySelectorAll("[data-role]")) {
    button.addEventListener("click", async () => {
      if (state.busy || !confirm("Zuordnung entfernen? Bereits vergebene Discord-Rollen werden nicht entfernt.")) return;
      state.busy = true; button.disabled = true;
      try {
        await api(pathOf(m) + "/remove", "POST", { roleId: button.dataset.role });
        await loadData(); notify("Zuordnung entfernt.");
      } catch (error) { notify(error.message, true); }
      finally { state.busy = false; button.disabled = false; }
    });
  }
}
function renderEditor() {
  const editor = $("editor");
  editor.classList.remove("editor-enter");
  $("new-message").setAttribute("aria-pressed", String(state.view === "create"));
  $("attach-message").setAttribute("aria-pressed", String(state.view === "attach"));
  if (state.view === "detail" && state.active) detailView();
  else if (state.view === "attach") attachView();
  else createView();
  editor.classList.add("editor-enter");
}
async function openMessage(m) {
  state.view = "detail"; state.active = m; state.text = state.textError = null;
  const revision = ++state.revision;
  render();
  try {
    const result = await api(pathOf(m));
    if (revision !== state.revision) return;
    state.text = result.text;
  } catch (error) {
    if (revision !== state.revision) return;
    state.textError = error.message;
  }
  renderEditor();
}
function revealEditor() {
  if (window.matchMedia("(max-width: 900px)").matches)
    $("editor").scrollIntoView({ block: "start", behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "instant" : "smooth" });
}
function changeView(view) {
  if (!state.data || state.busy) return;
  state.view = view; state.active = null; state.revision++; render(); revealEditor();
}
$("new-message").addEventListener("click", () => changeView("create"));
$("attach-message").addEventListener("click", () => changeView("attach"));
$("message-search").addEventListener("input", () => { if (state.data) renderList(); });
$("guild-select").addEventListener("change", e => {
  if (state.busy) { e.target.value = state.guildId; return; }
  switchGuild(e.target.value);
});
$("refresh").addEventListener("click", async () => {
  if (state.busy || !state.guildId) return;
  state.busy = true; $("refresh").disabled = true;
  try {
    await api(base() + "/refresh", "POST");
    await loadData(); notify("Zähleraktualisierung angefordert.");
  } catch (error) { notify(error.message, true); }
  finally { state.busy = false; $("refresh").disabled = false; }
});
$("logout").addEventListener("click", async () => {
  try { await api("/api/logout", "POST"); location.assign("/"); }
  catch (error) { notify(error.message, true); }
});
init();
