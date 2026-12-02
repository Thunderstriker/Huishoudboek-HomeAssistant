import "./chart.umd.min.js";

const charts = new Map();
const millisPerDay = 86400000;
const shades = {
    light: { ink: "#37495d", grid: "#dce4ed", price: "#213247", support: "#08765b", resistance: "#ad4734", trigger: "#405bab", scenario: "#7845a1" },
    dark: { ink: "#d3e2dc", grid: "#455851", price: "#f0f7f3", support: "#58cfac", resistance: "#ffab98", trigger: "#a4bbff", scenario: "#d5a5ff" }
};

function layers(data, colors) {
    const datasets = [];
    for (const o of data.overlays) {
        const color = colors[o.kind];
        if (o.floor != null) {
            datasets.push({ data: o.data.map(p => ({ x: p.x, y: o.floor })), borderWidth: 0, pointRadius: 0, order: 4, showLegend: false });
            datasets.push({ label: o.label, data: o.data, borderColor: color, backgroundColor: `${color}26`,
                borderWidth: 0, pointRadius: 0, fill: "-1", order: 4 });
        } else {
            const scenario = o.kind === "scenario";
            const horizontal = o.data[0].y === o.data[1].y;
            datasets.push({ label: o.label, data: o.data, borderColor: color, backgroundColor: color,
                borderDash: scenario ? [7, 5] : horizontal ? [2, 4] : [], borderWidth: 2,
                pointRadius: scenario ? [0, 5] : horizontal ? [0, 3] : 3,
                pointHoverRadius: scenario ? [0, 7] : 3, role: scenario ? "scenario" : "overlay", order: 2 });
        }
    }
    if (data.signals.length) {
        const signalColor = ctx => ctx.raw?.bottom ? colors.support : colors.resistance;
        datasets.push({ label: data.signalLabel, role: "signals", data: data.signals, borderColor: colors.ink, showLine: false,
            pointStyle: ctx => ctx.raw?.bottom ? "triangle" : "rectRot", pointRadius: ctx => ctx.raw?.confirmed ? 5 : 4,
            pointBorderColor: signalColor, pointBorderWidth: 1.5,
            pointBackgroundColor: ctx => ctx.raw?.confirmed ? signalColor(ctx) : "transparent", order: 0 });
    }
    datasets.unshift({ label: data.closeLabel, role: "prices", data: data.prices, borderColor: colors.price, borderWidth: 1.5,
        pointRadius: ctx => {
            const i = ctx.dataIndex;
            const day = ctx.raw?.x;
            return data.prices[i - 1]?.x === day - 1 || data.prices[i + 1]?.x === day + 1 ? 0 : 2;
        }, spanGaps: 1, order: 1 });
    return datasets;
}

export function render(id, canvas, data) {
    const start = data.prices[0].x;
    const last = data.prices.at(-1).x;
    const dateFormat = new Intl.DateTimeFormat(data.locale, { month: "short", day: "numeric", year: "numeric", timeZone: "UTC" });
    const date = x => dateFormat.format(x * millisPerDay);
    const price = new Intl.NumberFormat(data.locale, { maximumFractionDigits: 8, minimumFractionDigits: 2 });
    const tick = new Intl.NumberFormat(data.locale, { maximumFractionDigits: 12 });
    const usd = value => `${price.format(value)} USD`;
    const theme = () => shades[document.documentElement.dataset.theme === "dark" ? "dark" : "light"];
    destroy(id);
    const colors = theme();
    const scenarioArea = {
        id: "cryptoScenarioArea",
        beforeDraw(chart) {
            if (data.scenarioEnd == null) return;
            const { ctx, chartArea, scales } = chart;
            const boundary = scales.x.getPixelForValue(last);
            ctx.save();
            ctx.fillStyle = `${theme().scenario}13`;
            ctx.fillRect(boundary, chartArea.top, chartArea.right - boundary, chartArea.bottom - chartArea.top);
            ctx.restore();
        }
    };
    const chart = new Chart(canvas, {
        type: "line", data: { datasets: layers(data, colors) }, plugins: [scenarioArea], options: {
            animation: false, parsing: false, maintainAspectRatio: false, locale: data.locale,
            interaction: { mode: "nearest", axis: "x", intersect: false },
            scales: {
                x: { type: "linear", min: start === last && data.scenarioEnd == null ? start - 1 : start,
                    max: data.scenarioEnd ?? (start === last ? last + 1 : last),
                    ticks: { color: colors.ink, maxTicksLimit: 5, maxRotation: 0, precision: 0, callback: date },
                    grid: { color: colors.grid } },
                y: { title: { display: true, text: data.priceAxis, color: colors.ink }, grace: "5%",
                    ticks: { color: colors.ink, maxTicksLimit: 6, callback: value => tick.format(value) }, grid: { color: colors.grid } }
            },
            plugins: {
                legend: { position: "bottom", onClick: null, labels: { color: colors.ink, boxWidth: 16,
                    usePointStyle: false, filter: (item, chartData) => chartData.datasets[item.datasetIndex].showLegend !== false } },
                tooltip: {
                    filter: item => item.dataset.role === "prices" || item.dataset.role === "signals" ||
                        (item.dataset.role === "scenario" && item.dataIndex === 1),
                    callbacks: {
                        title: ([item]) => !item ? "" : item.dataset.role === "scenario"
                            ? dateFormat.formatRange((data.scenarioEnd - 6) * millisPerDay, data.scenarioEnd * millisPerDay)
                            : date(item.parsed.x),
                        label: ({ dataset, raw }) => dataset.role === "prices"
                            ? [`${data.closeLabel}: ${usd(raw.y)}`, `${data.opens}: ${usd(raw.open)}`,
                                `${data.highs}: ${usd(raw.high)}`, `${data.lows}: ${usd(raw.low)}`]
                            : `${raw.note ?? dataset.label}: ${usd(raw.y)}`
                    }
                }
            }
        }
    });
    const observer = new MutationObserver(() => {
        const next = theme();
        chart.data.datasets = layers(data, next);
        chart.options.plugins.legend.labels.color = next.ink;
        for (const scale of Object.values(chart.options.scales)) {
            scale.ticks.color = next.ink;
            scale.grid.color = next.grid;
            if (scale.title) scale.title.color = next.ink;
        }
        chart.update("none");
    });
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    charts.set(id, { chart, observer });
}

export function destroy(id) {
    const entry = charts.get(id);
    if (!entry) return;
    charts.delete(id);
    entry.observer.disconnect();
    entry.chart.destroy();
}
