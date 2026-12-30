import { expect, test } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { REPO_ROOT } from './harness/jellyfin.mjs';
import { harness } from './harness/settings-page.mjs';

// The browser install warning, in a real Jellyfin Web. The script is added to the page the way
// JavaScript Injector would, and the server sends the message over the browser's own session.

const POSITIONS = {
    TopLeft: ['left', 'top'],
    TopCenter: ['middle', 'top'],
    TopRight: ['right', 'top'],
    CenterLeft: ['left', 'middle'],
    Center: ['middle', 'middle'],
    CenterRight: ['right', 'middle'],
    BottomLeft: ['left', 'bottom'],
    BottomCenter: ['middle', 'bottom'],
    BottomRight: ['right', 'bottom']
};

const dialog = page => page.locator('.transcode-guard-dialog');
const dismiss = page => page.locator('.transcode-guard-dismiss');
const focusIsInWarning = page => page.evaluate(() => document.activeElement?.id === 'transcode-guard-browser-nag');

async function openHome(page) {
    const connected = page.waitForEvent('websocket').then(socket => socket.waitForEvent('framereceived'));
    await page.goto(`${harness().base}/web/#/home`);
    await connected;
    await page.addScriptTag({ path: join(REPO_ROOT, 'Browser', 'TranscodeGuardBrowser.js') });
}

async function warn(page, args = {}) {
    const { api } = harness();
    const deviceId = await page.evaluate(() => window.ApiClient.deviceId());
    const [session] = await api.request('GET', `/Sessions?deviceId=${encodeURIComponent(deviceId)}`);
    const title = `Warning ${randomUUID()}`;
    await api.request('POST', `/Sessions/${session.Id}/Command`, {
        Name: 'DisplayMessage',
        Arguments: {
            Header: title,
            Text: 'Harness message.',
            TimeoutMs: '1000',
            TranscodeGuardNag: '1',
            TranscodeGuardNagId: randomUUID(),
            TranscodeGuardTitle: title,
            TranscodeGuardMessage: 'Harness message.',
            TranscodeGuardReason: 'Video codec not supported',
            TranscodeGuardInstallUrl: 'https://example.com/client',
            ...args
        }
    });
    await expect(page.locator('.transcode-guard-title')).toHaveText(title);
}

async function placement(page) {
    const box = await dialog(page).boundingBox();
    const { width, height } = page.viewportSize();
    const third = (center, size, names) => names[Math.floor(center / size * 3)];
    return [
        third(box.x + box.width / 2, width, ['left', 'middle', 'right']),
        third(box.y + box.height / 2, height, ['top', 'middle', 'bottom'])
    ];
}

test('without a style or position it is the centered dialog that blocks the page', async ({ page }) => {
    await openHome(page);
    await warn(page);

    await expect(dialog(page)).toHaveAttribute('role', 'dialog');
    await expect(dialog(page)).toHaveAttribute('aria-modal', 'true');
    expect(await placement(page)).toEqual(['middle', 'middle']);
    expect(await focusIsInWarning(page)).toBe(true);
    expect(await page.evaluate(() => document.elementFromPoint(5, 5).id)).toBe('transcode-guard-browser-nag');

    await page.keyboard.press('Escape');
    await expect(dialog(page)).toHaveCount(0);
});

test('a style or position the script does not know falls back to the default', async ({ page }) => {
    await openHome(page);
    await warn(page, { TranscodeGuardStyle: 'constructor', TranscodeGuardPosition: 'Middle' });

    await expect(dialog(page)).toHaveAttribute('role', 'dialog');
    expect(await placement(page)).toEqual(['middle', 'middle']);
});

for (const style of ['Subtle', 'Standard']) {
    test(`every position puts the ${style} warning where it says`, async ({ page }) => {
        await openHome(page);
        for (const [position, expected] of Object.entries(POSITIONS)) {
            await warn(page, { TranscodeGuardStyle: style, TranscodeGuardPosition: position });
            expect(await placement(page), position).toEqual(expected);
        }
    });
}

for (const style of ['Subtle', 'Friendly']) {
    test(`the ${style} warning leaves the page usable and the focus alone`, async ({ page }) => {
        await openHome(page);
        await page.evaluate(() => {
            document.body.insertAdjacentHTML('beforeend',
                '<div style="position: fixed; top: 0; left: 0; z-index: 9999"><input id="before"><input id="after"></div>');
            document.getElementById('before').focus();
        });
        await warn(page, { TranscodeGuardStyle: style, TranscodeGuardPosition: 'BottomRight' });

        await expect(dialog(page)).toHaveAttribute('role', 'alert');
        await expect(page.locator('#before')).toBeFocused();

        // The page behind takes the click, and closing the card does not pull the focus back.
        await page.locator('#after').click();
        await dismiss(page).evaluate(button => button.click());
        await expect(dialog(page)).toHaveCount(0);
        await expect(page.locator('#after')).toBeFocused();
    });
}

test('the Aggressive warning cannot be closed until its countdown ends', async ({ page }) => {
    await openHome(page);
    await warn(page, { TranscodeGuardStyle: 'Aggressive' });

    await expect(dismiss(page)).toBeDisabled();
    await expect(dismiss(page)).toHaveText(/^Continue \(\d\)$/);
    await page.keyboard.press('Escape');
    await expect(dialog(page)).toBeVisible();

    await expect(dismiss(page)).toHaveText('Continue');
    await expect(dismiss(page)).toBeEnabled();
    await page.keyboard.press('Escape');
    await expect(dialog(page)).toHaveCount(0);
});
