// Run only against a fresh, disposable local --preview administration.
import assert from "node:assert/strict";
const { chromium } = await import(process.env.PLAYWRIGHT_MODULE || "playwright");
const base = process.env.UI_PREVIEW_URL || "http://127.0.0.1:5199/";
assert.match(base, /^http:\/\/(127\.0\.0\.1|localhost):\d+\/$/);
const browser = await chromium.launch({ channel: "msedge", headless: true });
const page = await browser.newPage({ viewport: { width: 1440, height: 1000 }, locale: "nl-NL" });
const errors = [];
page.on("pageerror", error => errors.push(error.message));

const rows = Array.from({ length: 86 }, (_, i) => {
    const date = new Date(Date.UTC(2024, 0, 1 + i)).toISOString().slice(0, 10);
    const price = i < 35 ? [110, 100, 116, 115, 108][Math.floor(i / 7)] : i < 42 ? [107, 109, 112, 110, 106, 104, 103][i - 35] : i === 44 ? 113 : 120;
    return date + "," + (i === 42 ? "99,101,98,100," : i === 43 ? "100,115,99,114,100" : `${price},${price + 1},${price - 1},${price},100`);
});

async function open(path) {
    await page.goto(new URL(path, base).href);
    await page.waitForSelector('html[data-interactive="true"]');
    assert.match(await page.locator(".topbar strong").innerText(), /demo/);
}

try {
    await open("cryptomonitor");
    await page.getByText(/De cryptomonitor staat uit/).waitFor();
    assert.equal(await page.locator('input[type="file"]').count(), 0);
    await open("meer");
    assert.equal(await page.getByRole("link", { name: "Cryptomonitor", exact: true }).count(), 0);
    await page.getByRole("link", { name: "Instellingen", exact: true }).click();
    const toggle = page.getByRole("checkbox", { name: "Cryptomonitor inschakelen" });
    const automatic = page.getByRole("checkbox", { name: "Automatische crypto-import inschakelen" });
    assert.equal(await toggle.isChecked(), false);
    assert.equal(await automatic.isChecked(), false);
    assert.equal(await automatic.isDisabled(), true);
    await toggle.check();
    await page.getByRole("link", { name: /Cryptomonitor openen/ }).waitFor();
    assert.equal(await automatic.isChecked(), false);
    assert.equal(await automatic.isEnabled(), true);
    await page.getByRole("link", { name: /Cryptomonitor openen/ }).click();
    await page.getByLabel("Naamcode van bron of beurs").fill("test-venue");
    await page.locator('input[type="file"]').setInputFiles({ name: "btc-usd.csv", mimeType: "text/csv", buffer: Buffer.from(
        ["date,open,high,low,close,volume", ...rows, rows[0], "bad,1,1,1,1,"].join("\n")) });
    await page.getByRole("button", { name: "CSV controleren" }).click();
    await page.getByText("Identieke dubbels overgeslagen: 1").waitFor();
    await page.getByText("Ongeldige regels: 1").waitFor();
    await page.getByRole("button", { name: "Nieuwe geldige koersen importeren" }).click();
    await page.getByText("86 nieuwe dagkoersen geïmporteerd.").waitFor();
    await page.getByRole("button", { name: "Herhaling uitvoeren" }).click();
    await page.getByRole("heading", { name: /Historische signalen.*BTC\/USD/ }).waitFor();
    await page.getByRole("img", { name: /Historische dagsloten/ }).waitFor();
    await page.getByRole("button", { name: /Details: 2024-02-13, Mogelijke bodem, Technisch bevestigd/ }).click();
    await page.getByText("Gemengde aanwijzingen", { exact: true }).first().waitFor();
    await page.getByText("Wacht op meer geïmporteerde dagkoersen", { exact: false }).waitFor();
    await page.getByRole("heading", { name: "Vergelijk met de eenvoudige basisregel" }).waitFor();

    await open("instellingen");
    assert.equal(await toggle.isChecked(), true);
    await toggle.uncheck();
    await page.getByText("Instelling voor de cryptomonitor opgeslagen.").waitFor();
    await open("cryptomonitor");
    await page.getByText(/De cryptomonitor staat uit/).waitFor();
    await open("instellingen");
    await toggle.check();
    await page.getByText("Instelling voor de cryptomonitor opgeslagen.").waitFor();
    await open("cryptomonitor");
    const saved = page.getByLabel("Bewaarde herhalingen");
    await saved.selectOption({ index: 1 });
    await page.getByRole("button", { name: "Herhaling openen" }).click();
    await page.getByRole("heading", { name: /Historische signalen.*test-venue/ }).waitFor();
    await page.context().addCookies([{ name: ".AspNetCore.Culture", value: "c=en-GB|uic=en-GB", url: base }]);
    await page.setViewportSize({ width: 390, height: 844 });
    await open("cryptomonitor");
    assert.equal(await page.locator("html").getAttribute("lang"), "en");
    await page.getByLabel("Saved replays").selectOption({ index: 1 });
    await page.getByRole("button", { name: "Open replay" }).click();
    await page.getByRole("heading", { name: /Historical signals.*test-venue/ }).waitFor();
    await page.getByRole("button", { name: /Details: 2024-02-13, Possible bottom, Technically confirmed/ }).click();
    await page.getByText("Known when the candle closed: 2024-02-14 at 00:00 UTC.").waitFor();
    assert.equal(await page.locator("#blazor-error-ui").isVisible(), false);
    assert.deepEqual(errors, []);
    console.log("Crypto monitor: opt-in, CSV review/import, replay/chart, signal details and saved replay passed.");
} finally {
    await browser.close();
}
