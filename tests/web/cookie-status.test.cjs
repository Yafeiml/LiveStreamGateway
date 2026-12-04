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

function cookieBadge(card, variant, label) {
    const badge = card.match(/<span class="cookie-tag-inline ([^"]+)"([^>]*)>\s*<span class="cookie-dot"[^>]*><\/span>\s*([^<]+)<\/span>/);
    assert.ok(badge, 'expected a Cookie label with a CSS dot');
    assert.equal(badge[1], variant);
    assert.equal(badge[3].trim(), label);
    return badge[2];
}

test('a sleeping platform with a configured but unchecked cookie stays neutral in the card and modal', () => {
    const ui = dashboard();
    const card = ui.card({ isCookieChecked: false });
    assert.match(cookieBadge(card, 'muted', '待检测'), /title="已配置，唤醒播放或手动检测后更新"/);
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status');
    assert.match(ui.tag.innerHTML, />待检测</);
    // Legacy /api/status lacks isCookieChecked and defaults both flags to false.
    cookieBadge(ui.card({}), 'muted', '待检测');
});

test('a checked channel shows expiry only for a definitive authentication failure', () => {
    for (const platform of ['bilibili', 'huya', 'douyu']) {
        const { card } = dashboard(platform);
        cookieBadge(card({ isCookieChecked: true }), 'expired', '已过期');
        cookieBadge(card({ isCookieChecked: true, isCookieValid: true }), 'active', '已授权');
        cookieBadge(card({ isCookieChecked: true, isCookieNetworkError: true }), 'active', '已授权');
    }
});

test('a new platform check updates the card even when the channel snapshot predates it', () => {
    const ui = dashboard();
    ui.state.cookieStatuses.bilibili = { isValid: true, username: 'A&B', message: '有效' };
    cookieBadge(ui.card({ isCookieChecked: false }), 'active', '已授权');
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status valid');
    assert.match(ui.tag.innerHTML, />已授权 · A&amp;B</);
    ui.state.cookieStatuses.bilibili = { isValid: false, message: '会话已失效' };
    assert.match(cookieBadge(ui.card({ isCookieChecked: false }), 'expired', '已过期'), /会话已失效/);
    ui.renderModal();
    assert.equal(ui.tag.className, 'cookie-badge-status expired');
    assert.match(ui.tag.innerHTML, />已过期 · 会话已失效</);
});

test('YouTube keeps its configured or anonymous labels independently of checks', () => {
    const ui = dashboard('youtube');
    cookieBadge(ui.card({ isCookieChecked: false }), 'active', '已配置');
    ui.renderModal();
    assert.match(ui.tag.innerHTML, />已配置</);
    ui.state.config.cookieConfigured.youtube = false;
    cookieBadge(ui.card({ isCookieConfigured: false }), 'muted', '匿名');
    ui.renderModal();
    assert.match(ui.tag.innerHTML, />匿名</);
});

test('unconfigured non-YouTube platforms offer login-free playback', () => {
    const ui = dashboard();
    ui.state.config.cookieConfigured.bilibili = false;
    cookieBadge(ui.card({ isCookieConfigured: false }), 'muted', '免登录');
    ui.renderModal();
    assert.match(ui.tag.innerHTML, />未配置</);
});

test('statistics and channel editor distinguish unchecked cookies from expired cookies', () => {
    const elements = new Map();
    function field(id) {
        if (!elements.has(id)) elements.set(id, { dataset: {}, style: {}, value: '' });
        return elements.get(id);
    }
    const ctx = vm.createContext({ document: { addEventListener() {}, getElementById: field } });
    app.runInContext(ctx);
    const state = vm.runInContext('appState', ctx);
    state.config = { cookieConfigured: {} };
    ctx.updatePlatformUi(null, false);
    const editor = field('channel-cookie-status-text');
    assert.equal(editor.textContent, '等待输入链接');
    function verify(label, summary) {
        ctx.updatePlatformUi('bilibili', true);
        assert.equal(editor.textContent, label);
        assert.equal(field('detected-platform-badge').textContent, '已识别：B站');
        ctx.updateCookieStatusSummary();
        assert.equal(field('stat-cookie-count').innerHTML.replace(/<[^>]+>/g, ''), summary);
    }
    verify('未配置（免登录）', '未配置');
    state.config.cookieConfigured.bilibili = true;
    verify('待检测', '已配置 1 个平台');
    state.cookieStatuses.bilibili = { isValid: false, isNetworkError: true };
    verify('已授权', '已配置 1 个平台');
    state.cookieStatuses.bilibili = { isValid: false };
    verify('已过期', '已配置 1 个 · 有过期');
});
