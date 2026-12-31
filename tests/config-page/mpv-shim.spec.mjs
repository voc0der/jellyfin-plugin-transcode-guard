import { devices, expect, test } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { ADMIN, REPO_ROOT } from './harness/jellyfin.mjs';
import { harness } from './harness/settings-page.mjs';

// The MPV Shim auto-select, in a real Jellyfin Web. The script is part of the page from the start,
// the way JavaScript Injector serves a public script, and each shim is a session of its own that
// holds its connection to the server open like the real one.

const SHIM = 'Jellyfin MPV Shim';
const GUEST = { name: 'guest', password: 'guest-harness-pw' };

// The cast button names the selected device, and is a bare icon while the browser itself plays.
const selected = page => page.locator('[aria-controls="app-remote-play-active-menu"]');
const nothingSelected = page => page.locator('[aria-controls="app-remote-play-menu"]');
const shims = [];

async function call(method, path, { client, device, token, body }) {
    const response = await fetch(harness().base + path, {
        method,
        headers: {
            'Content-Type': 'application/json',
            Authorization: `MediaBrowser Client="${client}", Device="${device}", DeviceId="${device}", Version="2.0.0"`
                + (token ? `, Token="${token}"` : '')
        },
        body: JSON.stringify(body)
    });
    expect(response.ok, `${method} ${path} -> ${response.status}`).toBe(true);
    const text = await response.text();
    return text ? JSON.parse(text) : null;
}

const controllable = async device => (await harness().api.request('GET', `/Sessions?controllableByUserId=${harness().users.admin}`))
    .filter(session => session.DeviceId === device);

async function startShim(user = ADMIN, device = `shim-${randomUUID().slice(0, 8)}`) {
    const as = { client: SHIM, device };
    const { AccessToken: token } = await call('POST', '/Users/AuthenticateByName', {
        ...as, body: { Username: user.name, Pw: user.password }
    });
    await call('POST', '/Sessions/Capabilities/Full', {
        ...as, token, body: { PlayableMediaTypes: ['Audio', 'Video'], SupportedCommands: [], SupportsMediaControl: true }
    });

    const socket = new WebSocket(`${harness().base.replace('http', 'ws')}/socket?ApiKey=${token}&deviceId=${device}`);
    await new Promise((opened, failed) => {
        socket.onopen = opened;
        socket.onerror = failed;
    });
    await expect.poll(async () => (await controllable(device)).length).toBe(1);

    const shim = {
        device,
        close: async () => {
            socket.close();
            await expect.poll(async () => (await controllable(device)).length).toBe(0);
        }
    };
    shims.push(shim);
    return shim;
}

async function installScript(context) {
    // Chromium does not see that a page answered by a route came from this machine, and would keep
    // its WebSocket from connecting back to it.
    await context.grantPermissions(['local-network-access']);
    await context.route(/\/transcode-guard-shim\.js$/, route => route.fulfill({
        path: join(REPO_ROOT, 'Browser', 'TranscodeGuardMpvShim.js'),
        contentType: 'text/javascript'
    }));
    await context.route(url => /\/web\/(index\.html)?$/.test(url.pathname), async route => {
        const response = await route.fetch();
        const body = (await response.text()).replace('</body>', '<script defer src="/transcode-guard-shim.js"></script></body>');
        await route.fulfill({ response, body });
    });
}

// Resolves once the script has asked for the user's shims, so a test that expects nothing to be
// selected does not pass by looking too early.
function shimsAsked(page) {
    return page.waitForResponse(response => /\/Sessions\?ControllableByUserId=/i.test(response.url()));
}

async function openHome(page) {
    await page.goto(`${harness().base}/web/#/home`);
    await expect(selected(page).or(nothingSelected(page))).toBeVisible();
}

async function signIn(page, user) {
    await page.locator('#txtManualName').fill(user.name);
    await page.locator('#txtManualPassword').fill(user.password);
    await page.locator('#txtManualPassword').press('Enter');
    await page.waitForURL(/#\/home/);
}

async function disconnect(page) {
    await selected(page).click();
    await page.getByRole('menuitem', { name: 'Disconnect' }).click();
    await expect(nothingSelected(page)).toBeVisible();
}

async function expectNothingSelected(page) {
    // Long enough for the two requests that follow the first one, and for the header to change.
    await page.waitForTimeout(1500);
    await expect(nothingSelected(page)).toBeVisible();
}

test.beforeEach(async ({ context }) => {
    await installScript(context);
});

test.afterEach(async () => {
    await Promise.all(shims.splice(0).map(shim => shim.close()));
});

test('the viewer\'s own shim is selected on a page load, and nobody else\'s', async ({ page }) => {
    await startShim(GUEST);
    const own = await startShim();

    await openHome(page);
    await expect(selected(page)).toHaveText(own.device);
});

test.describe('signed out', () => {
    test.use({ storageState: { cookies: [], origins: [] } });

    test('signing in selects the shim, and signing out hands it to nobody else', async ({ page }) => {
        const own = await startShim();

        await page.goto(`${harness().base}/web/`);
        await signIn(page, ADMIN);
        await expect(selected(page)).toHaveText(own.device);

        await page.evaluate(() => window.Dashboard.logout());
        await page.waitForURL(/#\/login/);
        const asked = shimsAsked(page);
        await signIn(page, GUEST);
        await asked;
        await expectNothingSelected(page);
    });
});

test('a shim at another address is left alone', async ({ page }) => {
    await startShim();
    await page.route(/\/Sessions\?DeviceId=/i, async route => {
        const response = await route.fetch();
        const sessions = await response.json();
        await route.fulfill({ response, json: sessions.map(session => ({ ...session, RemoteEndPoint: '203.0.113.7' })) });
    });

    const asked = shimsAsked(page);
    await openHome(page);
    await asked;
    await expectNothingSelected(page);
});

test('with two shims at this address, neither is selected', async ({ page }) => {
    await startShim();
    await startShim();

    const asked = shimsAsked(page);
    await openHome(page);
    await asked;
    await expectNothingSelected(page);
});

test('switching back to the browser lasts until the tab is closed', async ({ context, page }) => {
    const own = await startShim();
    await openHome(page);
    await expect(selected(page)).toHaveText(own.device);

    await disconnect(page);
    await page.reload();
    await openHome(page);
    await expectNothingSelected(page);

    const another = await context.newPage();
    await openHome(another);
    await expect(selected(another)).toHaveText(own.device);
});

test('a shim that closed and came back is selected again', async ({ page }) => {
    const own = await startShim();
    await openHome(page);
    await expect(selected(page)).toHaveText(own.device);

    await own.close();
    await expect(nothingSelected(page)).toBeVisible();
    await startShim(ADMIN, own.device);
    await page.reload();
    await expect(selected(page)).toHaveText(own.device);
});

test('a browser that started playing in the meantime is left alone', async ({ page }) => {
    await startShim();

    // Jellyfin Web's playback manager, found the way the script finds it.
    await page.addInitScript(() => {
        let events;
        Object.defineProperty(window, 'Events', {
            get: () => events,
            set: value => {
                events = value;
                const { on } = value;
                value.on = function (target) {
                    if (target?.trySetActivePlayer) {
                        window.harnessPlayer = target;
                    }

                    return on.apply(this, arguments);
                };
            }
        });
    });
    await page.route(/\/Sessions\?DeviceId=/i, async route => {
        await page.evaluate(() => { window.harnessPlayer.isPlaying = () => true; });
        await route.continue();
    });

    const answered = page.waitForResponse(/\/Sessions\?DeviceId=/i);
    await openHome(page);
    await answered;
    await expectNothingSelected(page);
});

test('another device chosen with Jellyfin Web\'s own auto cast wins', async ({ page }) => {
    await startShim();
    const other = await startShim(GUEST);
    const [chosen] = await controllable(other.device);

    // Jellyfin Web has read its setting by now, so only the script can still act on it.
    await page.route(/\/Sessions\?DeviceId=/i, async route => {
        await page.evaluate(id => window.localStorage.setItem('autocastPlayerId', id), chosen.Id);
        await route.continue();
    });

    const answered = page.waitForResponse(/\/Sessions\?DeviceId=/i);
    await openHome(page);
    await answered;
    await expectNothingSelected(page);
});

test.describe('on a phone', () => {
    const { defaultBrowserType, ...phone } = devices['Pixel 7'];
    test.use(phone);

    test('the computer\'s shim is not selected', async ({ page }) => {
        await startShim();

        let asked = 0;
        page.on('request', request => { asked += /\/Sessions\?ControllableByUserId=/i.test(request.url()) ? 1 : 0; });
        await page.goto(`${harness().base}/web/#/home`);
        await page.waitForFunction(() => document.documentElement.classList.contains('layout-mobile'));
        await page.waitForFunction(() => window.ApiClient?.getCurrentUserId());
        await page.waitForTimeout(2500);
        expect(asked).toBe(0);
    });
});
