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
const trendRows = Array.from({ length: 70 }, (_, i) => {
    const date = new Date(Date.UTC(2024, 0, 1 + i)).toISOString().slice(0, 10);
    const price = i === 64 ? 64 : i === 66 ? 59 : [52, 50, 53, 85, 72, 80, 68, 76, 66, 61][Math.floor(i / 7)];
    return `${date},${price},${price + 1},${price - 1},${price},100`;
});

async function renderedChart(canvas) {
    const id = await canvas.getAttribute("aria-describedby");
    await page.waitForFunction(id => {
        const element = document.querySelector(`canvas[aria-describedby="${id}"]`);
        return element && !!globalThis.Chart?.getChart(element)?.scales.y;
    }, id);
    return id;
}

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
    const overview = page.getByRole("img", { name: /Dagkoersen, weektrends/ });
    await renderedChart(overview);
    const trend = page.getByRole("heading", { name: "Laatste trend en vooruitblik" }).locator("..");
    await trend.getByLabel("Koersen bekijken op datum (UTC)").fill("2024-02-13");
    await trend.getByText("Opening: 100,00 USD · Hoog: 115,00 USD · Laag: 99,00 USD · Slot: 114,00 USD").waitFor();
    await page.getByRole("button", { name: "Herhaling uitvoeren" }).click();
    await page.getByRole("heading", { name: /Historische signalen.*BTC\/USD/ }).waitFor();
    await page.getByRole("img", { name: /Historische dagsloten/ }).waitFor();
    await page.getByRole("button", { name: /Details: 2024-02-13, Mogelijke bodem, Technisch bevestigd/ }).click();
    await page.getByText("Gemengde aanwijzingen", { exact: true }).first().waitFor();
    await page.getByText("Wacht op meer geïmporteerde dagkoersen", { exact: false }).waitFor();
    await page.getByRole("heading", { name: "Vergelijk met de eenvoudige basisregel" }).waitFor();
    const replayId = await renderedChart(page.getByRole("img", { name: /Historische dagsloten/ }));
    await page.waitForFunction(id => Chart.getChart(document.querySelector(`canvas[aria-describedby="${id}"]`))
        .data.datasets.some(series => series.label === "Bevestigingsniveau (USD)"), replayId);

    await page.getByLabel("Naamcode van bron of beurs").fill("trend-fixture");
    await page.getByLabel("Paar").selectOption("EthUsd");
    await page.locator('input[type="file"]').setInputFiles({ name: "eth-usd.csv", mimeType: "text/csv", buffer: Buffer.from(
        ["date,open,high,low,close,volume", ...trendRows].join("\n")) });
    await page.getByRole("button", { name: "CSV controleren" }).click();
    await page.getByRole("button", { name: "Nieuwe geldige koersen importeren" }).click();
    await page.getByText("70 nieuwe dagkoersen geïmporteerd.").waitFor();
    await trend.getByText(/Weektrend: dalend/).waitFor();
    await trend.getByText(/rond week 5.*50,50 USD/).waitFor();
    await trend.getByText(/mist minstens één recent dagslot/).waitFor();
    const overviewId = await renderedChart(overview);
    await page.waitForFunction(id => {
        const chart = Chart.getChart(document.querySelector(`canvas[aria-describedby="${id}"]`));
        if (!chart) return false;
        const { data: { datasets }, scales } = chart;
        return scales.y.options.title.text === "USD" && scales.x.ticks.some(tick => tick.label.includes("2024")) &&
            datasets.some(d => d.label === "Wekelijkse toppen") && datasets.some(d => d.label === "Wekelijkse bodems") &&
            datasets.some(d => d.label === "Steun" && d.fill === "-1") &&
            datasets.some(d => d.role === "scenario" && d.borderDash.length && d.data[1].y === 50.5);
    }, overviewId);
    const pricePoint = await overview.evaluate(canvas => {
        const chart = Chart.getChart(canvas);
        const point = chart.getDatasetMeta(0).data[10];
        return { x: point.x, y: point.y };
    });
    await overview.hover({ position: pricePoint });
    await page.waitForFunction(id => Chart.getChart(document.querySelector(`canvas[aria-describedby="${id}"]`)).tooltip.body
        ?.some(item => item.lines.some(line => line.includes("50,00 USD"))), overviewId);
    const scenarioPoint = await overview.evaluate(canvas => {
        const chart = Chart.getChart(canvas);
        const index = chart.data.datasets.findIndex(d => d.role === "scenario");
        const point = chart.getDatasetMeta(index).data[1];
        return { x: point.x, y: point.y };
    });
    await overview.hover({ position: scenarioPoint });
    await page.waitForFunction(id => Chart.getChart(document.querySelector(`canvas[aria-describedby="${id}"]`)).tooltip.body
        ?.some(item => item.lines.some(line => line.includes("Voorwaardelijke vooruitblik: 50,50 USD"))), overviewId);
    const trendSeries = page.getByLabel("Te volgen koersreeks");
    await trendSeries.selectOption({ label: "BTC/USD · test-venue" });
    await trend.locator("strong").filter({ hasText: /BTC\/USD · test-venue/ }).waitFor();
    await trendSeries.selectOption({ label: "ETH/USD · trend-fixture" });
    await page.getByRole("button", { name: "Koersreeksen vernieuwen" }).click();
    await trend.getByText(/rond week 5.*50,50 USD/).waitFor();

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
    await renderedChart(page.getByRole("img", { name: /Daily prices, weekly trends/ }));
    await page.getByLabel("Saved replays").selectOption({ index: 1 });
    await page.getByRole("button", { name: "Open replay" }).click();
    await page.getByRole("heading", { name: /Historical signals.*test-venue/ }).waitFor();
    await page.getByRole("button", { name: /Details: 2024-02-13, Possible bottom, Technically confirmed/ }).click();
    await page.getByText("Known when the candle closed: 2024-02-14 at 00:00 UTC.").waitFor();
    assert.equal(await page.locator("#blazor-error-ui").isVisible(), false);
    assert.deepEqual(errors, []);
    console.log("Crypto monitor: opt-in, import, latest trend and outlook, prices, replay overlays and saved replay passed.");
} finally {
    await browser.close();
}
