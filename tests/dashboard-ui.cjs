// Browser smoke test against the read-only preview; Discord data is explicitly mocked.
const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
async function screenshot(page, name) {
  if (!process.env.UI_SCREENSHOTS_DIR) return;
  await page.evaluate(() => {
    document.activeElement?.blur();
    window.scrollTo(0, 0);
    document.getElementById("toast").hidden = true;
  });
  await page.waitForTimeout(500);
  await page.screenshot({ path: path.join(process.env.UI_SCREENSHOTS_DIR, name + ".png"), fullPage: true });
}
(async () => {
  const browser = await chromium.launch({
    ...(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH } : {}),
    headless: true, args: ["--no-sandbox"]
  });
  try {
    const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
    const errors = [];
    page.on("pageerror", e => errors.push(String(e)));
    let loggedIn = false;
    let avatarFailure = false;
    const avatarUrl = "https://cdn.discordapp.com/avatars/731000000000000009/0123456789abcdef0123456789abcdef.webp?size=128";
    // In CI, a tiny fixture verifies that the CDN image can load under the real CSP.
    const avatarFixture = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAADAAAAAwCAIAAADYYG7QAAAAxUlEQVR42u2XQQ6FIAxEpfn3+hfwLLrxGH/x9cRujQstw4iFTHfEZHgUOq3pO/6HSGFDsBCQgLoD+pRLbL/5uJyWtUQtlfjQCYWCZU/Q3H7lA3n2w5i6qDL/0YEkyYcE9AaQ3/QAe+zlyjxHx7oHnqHr/eBelsqH/EDdXmXfxMQI9MusV5XxhuCZKwvL6tD4FawOjV/HqtE41Vore256PJoyRgEJSECkSRTWbPDKuEm6VTOKCnEkMqIWRSH7ryPQCCsfihE7vjREG6O/cgEAAAAASUVORK5CYII=", "base64");
    await page.route("https://cdn.discordapp.com/avatars/**", async route => {
      if (avatarFailure) await route.fulfill({ status: 404, body: "not found" });
      else await route.fulfill({ status: 200, contentType: "image/png", body: avatarFixture });
    });
    const g = "731000000000000001", channel = "731000000000000002", message = "731000000000000003";
    const gaming = "731000000000000004", pvp = "731000000000000005", news = "731000000000000006", events = "731000000000000007";
    const data = {
      id: g, name: "Testserver", members: 132, userMembers: 130, botMembers: 2, complete: true,
      channels: [{ id: channel, name: "rollen", reactions: true, embeds: true }],
      roles: [{ id: gaming, name: "Gaming", assigned: true }, { id: pvp, name: "PvP", assigned: true },
        { id: news, name: "News", assigned: false }, { id: events, name: "Events", assigned: false }],
      messages: [{ id: message, channelId: channel, channel: "rollen", mode: "buttons",
        roles: [{ id: gaming, name: "Gaming", emoji: "🎮", count: 24 },
          { id: pvp, name: "PvP", emoji: "🏆", count: 16 }] }]
    };
    let text = "Wähle die Rollen, die zu dir passen!";
    let created = null;
    await page.route("**/api/**", async route => {
      const path = new URL(route.request().url()).pathname;
      const method = route.request().method();
      let body;
      if (path === "/api/session")
        body = loggedIn ? { configured: true, authenticated: true, online: true, user: { name: "Freddy", avatarUrl }, csrf: "ui-test" } :
          { configured: true, authenticated: false, online: true };
      else if (path === "/api/guilds") body = [{ id: g, name: data.name }];
      else if (path === "/api/guilds/" + g) body = data;
      else if (method === "POST" && path.endsWith("/roles")) {
        const p = route.request().postDataJSON(); assert.equal(route.request().headers()["x-csrf-token"], "ui-test");
        const role = data.roles.find(r => r.id === p.roleId); role.assigned = true;
        data.messages[0].roles.push({ id: role.id, name: role.name, emoji: p.emoji, count: 0 });
        body = { success: true };
      } else if (method === "POST" && path.endsWith("/remove")) {
        const p = route.request().postDataJSON();
        data.roles.find(r => r.id === p.roleId).assigned = false;
        data.messages[0].roles = data.messages[0].roles.filter(r => r.id !== p.roleId);
        body = { success: true };
      } else if (method === "POST" && path.endsWith("/messages")) {
        created = route.request().postDataJSON();
        const id = "731000000000000008";
        const roles = created.roles.map(binding => {
          const role = data.roles.find(r => r.id === binding.roleId);
          role.assigned = true;
          return { id: role.id, name: role.name, emoji: binding.emoji, count: 0 };
        });
        data.messages.push({ id, channelId: channel, channel: "rollen", mode: created.mode, roles });
        body = { id, channelId: channel, mode: created.mode, added: roles.length };
      } else if (method === "GET" && path.endsWith("/" + message)) body = { text };
      else if (method === "GET" && path.endsWith("/731000000000000008")) body = { text: created.text };
      else if (method === "PUT" && path.endsWith("/" + message)) {
        text = route.request().postDataJSON().text; body = { success: true };
      } else body = { success: true };
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    });
    await page.goto(process.env.UI_URL || "http://127.0.0.1:18080/");
    await page.locator("#login:visible").waitFor();
    assert.equal(await page.locator("#login-link").isVisible(), true);
    await screenshot(page, "01-login");
    loggedIn = true;
    await page.reload(); await page.locator("#edit-form").waitFor();
    assert.equal(await page.locator("#library-panel").isVisible(), true);
    await page.locator("#avatar-image:visible").waitFor();
    assert.equal(await page.locator("#avatar-image").getAttribute("src"), avatarUrl);
    assert.equal(await page.locator("#avatar-fallback").isVisible(), false);
    assert.ok(await page.locator("#avatar-image").evaluate(img => img.naturalWidth > 0));
    const libraryBox = await page.locator("#library-panel").boundingBox();
    const detailBox = await page.locator("#editor").boundingBox();
    assert.ok(detailBox.x >= libraryBox.x + libraryBox.width - 1);
    assert.match(await page.locator(".work-grid").evaluate(e => getComputedStyle(e).backgroundImage), /radial-gradient/);
    // Catch a mixed old stylesheet/new markup: the editor cannot collapse into a narrow column.
    assert.ok(detailBox.width > 700);
    assert.ok(await page.locator(".metrics").evaluate(e => e.getBoundingClientRect().width > 1000));
    assert.match(await page.locator('link[rel="stylesheet"]').getAttribute("href"), /^\/styles\.css\?v=[0-9a-f]{16}$/);
    assert.match(await page.locator('script[src]').getAttribute("src"), /^\/app\.js\?v=[0-9a-f]{16}$/);
    avatarFailure = true;
    await page.reload(); await page.locator("#edit-form").waitFor();
    await page.waitForFunction(() => document.getElementById("avatar-image").complete);
    assert.equal(await page.locator("#avatar-image").isVisible(), false);
    assert.equal(await page.locator("#avatar-fallback").textContent(), "F");
    avatarFailure = false;
    await page.reload(); await page.locator("#edit-form").waitFor();
    await page.locator("#avatar-image:visible").waitFor();
    await screenshot(page, "02-dashboard");
    await page.locator("#message-search").fill("PvP");
    assert.equal(await page.locator(".message-card").count(), 1);
    await page.locator("#message-search").fill("keine passende nachricht");
    assert.equal(await page.locator(".message-card").count(), 0);
    await page.locator("#message-search").fill("");
    assert.equal(await page.locator(".message-card").count(), 1);
    assert.equal(await page.locator("#metric-members").textContent(), "132");
    assert.equal(await page.locator("#metric-user-members").textContent(), "130");
    assert.equal(await page.locator("#metric-bot-members").textContent(), "2");
    assert.equal(await page.locator("#member-state").isVisible(), false);
    data.complete = false; data.userMembers = data.botMembers = null;
    await page.locator("#refresh").click();
    await page.waitForFunction(() => document.getElementById("metric-user-members").textContent === "—");
    assert.equal(await page.locator("#metric-bot-members").textContent(), "—");
    assert.equal(await page.locator("#member-state").isVisible(), true);
    data.complete = true; data.userMembers = 130; data.botMembers = 2;
    await page.locator("#refresh").click();
    await page.waitForFunction(() => document.getElementById("metric-user-members").textContent === "130");
    await page.locator("#add-role").selectOption(news); await page.locator("#add-emoji").fill("🔔");
    await page.locator("#add-form button").click();
    await page.locator('[data-role="' + news + '"]').waitFor();
    await page.locator("#edit-text").fill("Test aktualisiert");
    await page.locator("#edit-form button").click();
    await page.waitForFunction(() => document.getElementById("toast").textContent.includes("gespeichert"));
    assert.equal(text, "Test aktualisiert");
    page.on("dialog", dialog => dialog.accept());
    await page.locator('[data-role="' + news + '"]').click();
    await page.locator('[data-role="' + news + '"]').waitFor({ state: "detached" });
    await page.locator("#new-message").click(); await page.locator("#create-form").waitFor();
    assert.equal(await page.locator(".message-preview").isVisible(), true);
    const editorBox = await page.locator(".composer-fields").boundingBox();
    const previewBox = await page.locator(".message-preview").boundingBox();
    assert.ok(previewBox.x >= editorBox.x + editorBox.width - 1);
    await page.locator("#create-channel").selectOption(channel);
    await page.locator("#create-text").fill("Testnachricht");
    assert.equal(await page.locator("#preview-text").textContent(), "Testnachricht");
    await page.locator("#create-role").selectOption(news);
    assert.match(await page.locator("#preview-options").textContent(), /News/);
    await page.locator("#create-mode").selectOption("reactions");
    assert.match(await page.locator("#create-role-add").textContent(), /Reaktion/);
    assert.equal(await page.locator(".preview-option.manage").count(), 0);
    await page.locator("#create-mode").selectOption("buttons");
    await page.locator("#create-role-add").click();
    assert.equal(await page.locator(".create-role-row").count(), 2);
    assert.equal(await page.locator('#create-role-1 option[value="' + news + '"]').isDisabled(), true);
    assert.equal(await page.locator("#create-role-add").isDisabled(), true);
    await page.locator('[data-remove-row]').last().click();
    assert.equal(await page.locator(".create-role-row").count(), 1);
    assert.equal(await page.locator("#create-role").inputValue(), news);
    await page.locator("#create-role-add").click();
    await page.locator("#create-role-2").selectOption(events);
    await page.locator("#create-emoji-2").fill("✅");
    await page.locator('#create-form button[type="submit"]').click();
    await page.waitForFunction(() => document.getElementById("toast").textContent.includes("unterschiedliches Emoji"));
    assert.equal(created, null);
    await page.locator("#create-emoji-2").fill("🎉");
    assert.match(await page.locator("#preview-options").textContent(), /🎉 Events/);
    await screenshot(page, "03-message-composer");
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth), false);
    assert.equal(await page.locator("#avatar-image").isVisible(), true);
    await screenshot(page, "04-mobile-composer");
    await page.emulateMedia({ reducedMotion: "reduce" });
    assert.ok(parseFloat(await page.locator(".editor-enter > .editor-header").evaluate(el => getComputedStyle(el).animationDuration)) < .01);
    await page.emulateMedia({ reducedMotion: "no-preference" });
    await page.locator('#create-form button[type="submit"]').click();
    await page.waitForFunction(() => document.getElementById("toast").textContent.includes("Rollennachricht erstellt"));
    assert.equal(created.mode, "buttons");
    assert.equal(created.text, "Testnachricht");
    assert.deepEqual(created.roles, [{ roleId: news, emoji: "✅" }, { roleId: events, emoji: "🎉" }]);
    assert.deepEqual(errors, []);
    console.log("Dashboard UI smoke passed: login, list, add/remove, edit, multi-role creation, duplicate validation, search, live preview, mobile, avatar and fallback, reduced motion.");
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
