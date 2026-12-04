const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const app = new vm.Script(readFileSync(join(__dirname, '../../wwwroot/js/app.js'), 'utf8'));

function dashboard(platform = 'bilibili') {
    const tag = {};
    const context = vm.createContext({ document: {
        addEventListener() {},
        getElementById(id) { return id === `${platform}-cookie-tag` ? tag : null; }
    } });
    app.runInContext(context);
    const state = vm.runInContext('appState', context);
    state.config = { cookieConfigured: { [platform]: true } };
    const channel = { id: 'sample', name: '测试频道', platform, enable: true,
        channelState: 'Sleeping', isCookieConfigured: true, isCookieValid: false, isCookieNetworkError: false };
    return { state, tag, renderModal: context.renderPlatformCookieCards,
        card: overrides => context.createChannelCardHtml({ ...channel, ...overrides }) };
}

test('a sleeping platform with a configured but unchecked cookie stays neutral in the card and modal', () => {
    const ui = dashboard();
    const card = ui.card({ isCookieChecked: false });
    assert.match(card, /cookie-tag-inline muted[^>]*>已配置（待检测）</);
    assert.doesNotMatch(card, /已过期|🟢 已授权/);
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status');
    assert.match(ui.tag.innerHTML, /已配置（待检测）/);
    // Legacy /api/status lacks isCookieChecked and defaults both flags to false.
    assert.match(ui.card({}), /已配置（待检测）/);
});

test('a checked channel shows expiry only for a definitive authentication failure', () => {
    for (const platform of ['bilibili', 'huya', 'douyu']) {
        const { card } = dashboard(platform);
        assert.match(card({ isCookieChecked: true }), /cookie-tag-inline expired[^>]*>🔴 已过期</);
        assert.match(card({ isCookieChecked: true, isCookieValid: true }), /cookie-tag-inline active[^>]*>🟢 已授权</);
        assert.match(card({ isCookieChecked: true, isCookieNetworkError: true }), /cookie-tag-inline active[^>]*>🟢 已授权</);
    }
});

test('a new platform check updates the card even when the channel snapshot predates it', () => {
    const ui = dashboard();
    ui.state.cookieStatuses.bilibili = { isValid: true, message: '有效' };
    assert.match(ui.card({ isCookieChecked: false }), /🟢 已授权/);
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status valid');
    ui.state.cookieStatuses.bilibili = { isValid: false, message: '会话已失效' };
    assert.match(ui.card({ isCookieChecked: false }), /🔴 已过期/);
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status expired');
});

test('YouTube keeps its configured or anonymous labels independently of checks', () => {
    const ui = dashboard('youtube');
    assert.match(ui.card({ isCookieChecked: false }), /cookie-tag-inline active">已配置</);
    ui.renderModal();
    assert.doesNotMatch(ui.tag.innerHTML, /待检测|已过期/);
    ui.state.config.cookieConfigured.youtube = false;
    assert.match(ui.card({ isCookieConfigured: false }), /匿名播放/);
    ui.renderModal();
    assert.match(ui.tag.innerHTML, /匿名播放/);
});
