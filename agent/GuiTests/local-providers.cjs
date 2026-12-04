const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { launchBrowser } = require('./browser-launch.cjs');

const directory = process.argv[2];
const { origin } = JSON.parse(fs.readFileSync(path.join(directory, 'ready.json'), 'utf8'));

(async () => {
    const browser = await launchBrowser();
    try {
        const page = await browser.newPage();
        page.setDefaultTimeout(12000);
        await page.goto(origin);
        const providerURL = `${origin}/models/local-providers`;
        assert.equal((await page.request.get(providerURL)).status(), 403);
        assert.equal((await page.request.post(providerURL, {
            headers: { Origin: 'https://other.invalid', 'X-Ensemble-Peers': '1' }, data: {}
        })).status(), 403);

        await page.locator('#settings-open').click();
        const editor = page.locator('#local-provider-settings');
        await editor.waitFor();
        for (const [label, port, mac, limit] of [
            ['GPU one', 4, '02:00:00:00:00:11', '1'], ['GPU two', 5, '02:00:00:00:00:22', '2']
        ]) {
            await editor.locator('#local-provider-choice').selectOption('');
            await editor.getByLabel('Provider name').fill(label);
            await editor.getByLabel('Base URL').fill(`http://127.0.0.1:${port}`);
            await editor.getByLabel('Wake-on-LAN MAC').fill(mac);
            await editor.getByLabel('Concurrent inference requests').fill(limit);
            await editor.getByLabel('Model names on the server, one per line').fill('shared-wire');
            await editor.getByRole('button', { name: 'Save local provider' }).click();
            await editor.getByRole('status').filter({ hasText: 'Saved. Choose a model in the Agent header.' }).waitFor();
        }
        await page.locator('#settings-close').click();

        const picker = page.locator('#model-choice');
        const values = {};
        for (const label of ['GPU one', 'GPU two']) {
            const option = picker.locator(`optgroup[label="${label}"] option[data-offering]`);
            assert.equal(await option.textContent(), `shared-wire · ${label}`);
            values[label] = await option.getAttribute('value');
        }
        assert.notEqual(values['GPU one'], values['GPU two']);
        const waitForModel = (label) => page.waitForFunction(value => {
            const select = document.querySelector('#model-choice');
            return select && !select.disabled && select.value === value;
        }, values[label]);
        for (const label of ['GPU two', 'GPU one']) {
            await picker.selectOption(values[label]);
            await waitForModel(label);
        }

        await page.getByRole('button', { name: 'Restore stopped-peer', exact: true }).click();
        await page.waitForFunction(() => !document.querySelector('#peer-create').disabled);
        const peerRoute = page.locator('#peer-model option[data-offering-key]').filter({ hasText: 'shared-wire · GPU two' });
        await page.locator('#peer-model').selectOption(await peerRoute.getAttribute('value'));
        await page.getByRole('button', { name: 'Save and retry', exact: true }).click();
        await page.locator('#peer-notice').filter({ hasText: 'Restored Agent stopped-peer' }).waitFor();
        await page.locator('button.tree-select[data-agent="stopped-peer"]').click();
        await waitForModel('GPU two');
        await page.locator('button.tree-select[data-agent="viewer"]').click();
        await waitForModel('GPU one');
        console.log('PASS GUI provider creation, exact model selection, and independent Agent routes');
    } finally {
        await browser.close();
        fs.writeFileSync(path.join(directory, 'stop'), 'stop');
    }
})().catch(error => { console.error(error); process.exitCode = 1; });
