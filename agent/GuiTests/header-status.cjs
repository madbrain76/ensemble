// Real shipped HTML/CSS, synthetic status text; no app socket or inference.
const { launchBrowser } = require('./browser-launch.cjs');
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const root = path.resolve(__dirname, '../gui/wwwroot');

(async () => {
    const server = http.createServer((req, res) => {
        const name = new URL(req.url, 'http://localhost').pathname;
        const file = path.resolve(root, '.' + (name === '/' ? '/index.html' : name));
        if (!file.startsWith(root + path.sep)) { res.writeHead(403).end(); return; }
        try {
            const data = fs.readFileSync(file);
            res.setHeader('Content-Type', file.endsWith('.css') ? 'text/css' :
                file.endsWith('.js') ? 'text/javascript' : file.endsWith('.html') ? 'text/html' : 'application/octet-stream');
            res.end(data);
        } catch { res.writeHead(404).end(); }
    });
    let browser;
    try {
        await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
        browser = await launchBrowser({ headless: true });
        const page = await browser.newPage();
        await page.route('**/*.js', route => route.request().url().endsWith('/layout.js') ? route.continue() : route.abort());
        let checks = 0;
        for (const width of [320, 390, 640, 1024, 2048]) {
            for (const font of [18, 28, 32]) {
                await page.setViewportSize({ width, height: 900 });
                await page.goto(`http://127.0.0.1:${server.address().port}/`);
                for (const label of ['paused · 12% context', 'toolspending · 100% context',
                    'inflight · 125% context', 'disconnected · context unknown']) {
                    await page.evaluate(({ font, label }) => {
                        document.documentElement.style.fontSize = font + 'px';
                        document.querySelector('#connection').textContent = 'Connected';
                        document.querySelector('#state').textContent = label;
                        document.querySelector('#model-choice').replaceChildren(new Option(
                            label.startsWith('disconnected') ? 'Qwen3.8-Flash-Next-NVFP4-yarn512-c4 · GPU workstation' : 'GPT-6 Astra', 'test'));
                        document.querySelector('#header-goal').textContent = 'Don’t Be Evil';
                    }, { font, label });
                    await page.waitForFunction(() => document.body.classList.contains('compact') ===
                        (innerWidth < 62 * parseFloat(getComputedStyle(document.documentElement).fontSize)));
                    const geometry = await page.evaluate(() => {
                        const rect = selector => {
                            const r = document.querySelector(selector).getBoundingClientRect();
                            return { left: r.left, right: r.right, top: r.top, bottom: r.bottom };
                        };
                        const labels = ['#connection', '#state'].map(selector => {
                            const e = document.querySelector(selector);
                            const range = document.createRange(); range.selectNodeContents(e);
                            const text = range.getBoundingClientRect();
                            return { selector, box: rect(selector), text: { left: text.left, right: text.right },
                                client: e.clientWidth, scroll: e.scrollWidth };
                        });
                        const header = document.querySelector('#status-bar');
                        const controls = [...header.querySelectorAll('.brand-mark, .run-state, #header-goal, #model-choice, #usage-meter > span, .status-actions > *')];
                        return {
                            labels, controls: controls.map(element => element.getBoundingClientRect().toJSON()),
                            header: rect('#status-bar'), start: rect('.brand-mark'), actions: rect('.status-actions'),
                            overflow: header.scrollWidth - header.clientWidth,
                            pageOverflow: document.documentElement.scrollWidth - innerWidth
                        };
                    });
                    const context = `${width}px / ${font}px / ${label}`;
                    for (const item of geometry.labels) {
                        assert(item.scroll <= item.client + 1, `${context}: ${item.selector} clips`);
                        assert(item.text.left >= item.box.left - 1 && item.text.right <= item.box.right + 1,
                            `${context}: text extends outside ${item.selector}`);
                    }
                    assert(geometry.overflow <= 1 && geometry.pageOverflow <= 1,
                        `${context}: horizontal overflow (${geometry.overflow}px header, ${geometry.pageOverflow}px page)`);
                    for (const control of geometry.controls) {
                        assert(control.left >= geometry.header.left - 1 && control.right <= geometry.header.right + 1,
                            `${context}: control outside header`);
                        assert(control.top >= geometry.header.top - 1 && control.bottom <= geometry.header.bottom + 1,
                            `${context}: control outside header vertically`);
                    }
                    for (const [index, first] of geometry.controls.entries()) {
                        for (const second of geometry.controls.slice(index + 1)) {
                            const x = Math.min(first.right, second.right) - Math.max(first.left, second.left);
                            const y = Math.min(first.bottom, second.bottom) - Math.max(first.top, second.top);
                            assert(x <= 1 || y <= 1, `${context}: header controls overlap`);
                        }
                    }
                    if (width <= 640) assert(geometry.actions.top >= geometry.start.bottom - 1, `${context}: controls did not wrap`);
                    if (width === 2048 && font === 18) assert(geometry.actions.top < geometry.start.bottom,
                        `${context}: wide header unexpectedly wrapped`);
                    checks++;
                }
            }
        }
        console.log(`PASS ${checks} header layouts with wrapping and visible controls`);
    } finally {
        try { if (browser) await browser.close(); }
        finally { await new Promise(resolve => server.close(resolve)); }
    }
})().catch(error => { console.error(error); process.exitCode = 1; });
