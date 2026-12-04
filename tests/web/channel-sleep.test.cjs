const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const webroot = join(__dirname, '../../wwwroot');
const script = new vm.Script(readFileSync(join(webroot, 'js/app.js'), 'utf8'));
const html = readFileSync(join(webroot, 'index.html'), 'utf8');

function dashboard() {
    const fields = new Map();
    function field(id) {
        if (!fields.has(id)) fields.set(id, { value: '', checked: false, dataset: {} });
        return fields.get(id);
    }
    const context = vm.createContext({ document: { addEventListener() {}, getElementById: field } });
    script.runInContext(context);
    return { context, field, state: vm.runInContext('appState', context) };
}

const channel = { id: 'sample', platform: 'huya', name: '测试', url: 'https://www.huya.com/sample', enable: true, hlsUrl: '/live/sample/stream.m3u8' };

test('the channel form has a single row for enable and sleep with inline help', () => {
    const row = html.match(/<div class="form-row switch-row">([\s\S]*?)<div class="modal-footer">/)[1];
    const labels = [...row.matchAll(/<label\b([^>]*)>([\s\S]*?)<\/label>/g)];
    assert.equal(labels.length, 2);
    const expected = [['channel-enable', '启用'], ['channel-auto-sleep', '按需休眠']];
    for (const [index, [id, text]] of expected.entries()) {
        assert.ok(labels[index][1].includes(`for="${id}"`));
        assert.ok(labels[index][2].includes(`id="${id}"`));
        assert.equal(labels[index][2].replace(/<[^>]*>/g, '').trim(), text);
    }
    assert.match(labels[0][1], /title="关闭后暂停推流并移出 M3U 列表"/);
    const hint = '无人观看超时后停止推流和上游探测，打开播放时自动唤醒';
    const help = row.match(/<span\b([^>]*class="inline-help"[^>]*)>\?<\/span>/)[1];
    for (const attr of ['aria-label', 'title']) assert.ok(help.includes(`${attr}="${hint}"`));
    assert.doesNotMatch(html, /channel-auto-sleep-hint/);
});

test('sleep preference defaults off, round-trips edits and clears when adding another channel', async () => {
    assert.match(html, /<input[^>]*type="checkbox"[^>]*id="channel-auto-sleep"[^>]*>/);
    assert.doesNotMatch(html.match(/<input[^>]*id="channel-auto-sleep"[^>]*>/)[0], /\bchecked\b/);
    assert.match(html, /<label[^>]*for="channel-auto-sleep"[\s\S]*?按需休眠[\s\S]*?<\/label>/);
    const { context, state, field } = dashboard();
    Object.assign(context, {
        openModal() {}, closeModal() {}, showToast() {}, loadConfig() {}, loadStatus() {},
        updatePlatformUi(platform) { field('channel-platform').value = platform || 'huya'; }
    });
    let saved;
    context.apiFetch = async (url, options) => {
        assert.equal(url, '/api/channels');
        saved = JSON.parse(options.body);
        return { ok: true };
    };
    state.config = { channels: [{ ...channel, autoSleep: true }] };
    context.openEditChannelModal(channel.id);
    assert.equal(field('channel-auto-sleep').checked, true);
    await context.saveChannel({ preventDefault() {} });
    assert.equal(saved.autoSleep, true);
    context.openAddChannelModal();
    assert.equal(field('channel-auto-sleep').checked, false);
    state.config.channels = [channel];
    context.openEditChannelModal(channel.id);
    await context.saveChannel({ preventDefault() {} });
    assert.equal(saved.autoSleep, false);
});

test('editing a sleeping YouTube channel uses presets without an unsolicited live probe', () => {
    const { context, state } = dashboard();
    const source = { ...channel, platform: 'youtube', url: 'https://www.youtube.com/@pgl/live', quality: '1080p60' };
    state.config = { channels: [source] };
    state.status = { channels: [{ ...source, channelState: 'Sleeping' }] };
    let cap;
    Object.assign(context, {
        openModal() {}, updatePlatformUi() {}, youtubeQualityHint() {},
        setYoutubeQualities(_options, selected) { cap = selected; },
        autoFetchChannelInfo() { assert.fail('unexpected upstream probe'); }
    });
    context.openEditChannelModal(channel.id);
    assert.equal(cap, '1080p60');
});

test('sleeping and waking channels accept preview, respecting disabled state and playback access', () => {
    const { context } = dashboard();
    const card = overrides => context.createChannelCardHtml({ ...channel, ...overrides });
    const sleeping = card({ channelState: 'Sleeping', autoSleep: true });
    assert.match(sleeping, /status-pill sleeping/);
    assert.match(sleeping, />休眠中</);
    assert.match(sleeping, />按需休眠</);
    assert.match(sleeping, /data-channel-action="preview"/);
    for (const channelState of ['Starting', 'Checking']) {
        assert.match(card({ channelState, autoSleepEnabled: true }), /data-channel-action="preview"/);
        assert.doesNotMatch(card({ channelState }), /data-channel-action="preview"|>按需休眠</);
    }
    assert.doesNotMatch(card({ enable: false, channelState: 'Sleeping' }), /data-channel-action="preview"|>休眠中</);
    assert.doesNotMatch(card({ channelState: 'Sleeping', hlsUrl: null }), /data-channel-action="preview"/);
});
