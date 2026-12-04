const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const webroot = join(__dirname, '../../wwwroot');
const script = new vm.Script(readFileSync(join(webroot, 'js/app.js'), 'utf8'));
const html = readFileSync(join(webroot, 'index.html'), 'utf8');
const liveUrl = 'https://www.youtube.com/@test/live';

function editor() {
    const fields = new Map();
    function field(id) {
        if (!fields.has(id)) fields.set(id, { value: '', dataset: {}, style: {} });
        return fields.get(id);
    }
    Object.assign(field('channel-quality'), {
        options: [{ value: 'OD', text: 'OD（原画）' }],
        replaceChildren(...options) { this.options = options; }
    });
    const ctx = vm.createContext({
        document: { getElementById: field, addEventListener() {} },
        URL, URLSearchParams, AbortController, clearTimeout,
        Option: class { constructor(text, value) { Object.assign(this, { text, value }); } }
    });
    script.runInContext(ctx);
    ctx.openModal = () => {};
    const state = vm.runInContext('appState', ctx);
    function enter(platform, url) {
        field('channel-url').value = url;
        ctx.updatePlatformUi(platform, Boolean(url));
    }
    function expectHint(text) {
        assert.equal(field('channel-quality-hint').textContent, text);
        assert.equal(field('channel-quality-hint').hidden, text === '');
    }
    return { ctx, field, state, enter, expectHint };
}

test('both help buttons provide the exact mouse and keyboard tooltip without a native title', () => {
    const tips = {
        'channel-quality-help': '优先按所选画质播放；若直播没有该档位或设备性能不足，会自动切换到可用画质。',
        'channel-sleep-help': '无人观看一段时间后自动停止推流并休眠，打开播放时自动唤醒。'
    };
    for (const [id, description] of Object.entries(tips)) {
        const tag = html.match(new RegExp(`<span\\b[^>]*id="${id}"[^>]*>\\?</span>`))[0];
        for (const attr of ['aria-label', 'data-tooltip']) assert.ok(tag.includes(`${attr}="${description}"`), id);
        assert.match(tag, /tabindex="0"/);
        assert.doesNotMatch(tag, /\btitle=/);
    }
    const row = html.match(/class="field-label-row">([\s\S]*?)<\/div>/)[1];
    assert.match(row, /<label[^>]*for="channel-quality"[^>]*>画质<\/label>/);
    assert.match(row, /id="channel-quality-help"[^>]*\bhidden\b/);
    assert.match(row, /<span[^>]*id="channel-quality-hint"[^>]*role="status"[^>]*hidden[^>]*><\/span>/);
    assert.match(html, /<select[^>]*id="channel-quality"[^>]*aria-describedby="channel-quality-help channel-quality-hint"/);
    assert.doesNotMatch(html, /<small[^>]*id="channel-quality-hint"/);
});

test('the quality label and help follow the platform through incomplete and cleared URLs', () => {
    const { enter, field, expectHint } = editor();
    for (const [platform, url, hint] of [
        ['youtube', 'https://www.youtube.com/watch?v=', '请补全链接'],
        ['youtube', liveUrl, ''], ['huya', 'https://www.huya.com/test', ''],
        ['douyu', 'https://www.douyu.com/1', ''], ['bilibili', 'https://live.bilibili.com/1', ''], [null, '', '']
    ]) {
        enter(platform, url);
        assert.equal(field('channel-quality-label').textContent, platform === 'youtube' ? '最高画质' : '画质');
        assert.equal(field('channel-quality-help').hidden, platform !== 'youtube');
        expectHint(hint);
    }
});

test('editing a sleeping, offline or scheduled YouTube channel is silent and keeps its selected preset', () => {
    const { ctx, state, field, expectHint } = editor();
    const source = { id: 'ch', platform: 'youtube', name: '测试', url: liveUrl, quality: '1080p60' };
    state.config = { channels: [source] };
    let calls = 0;
    ctx.apiFetch = async () => { calls++; return { ok: true, json: async () => ({}) }; };
    for (const [channelState, statusMessage] of [['Sleeping', '休眠中'], ['Offline', '未开播'], ['Offline', '已预约']]) {
        state.status = { channels: [{ ...source, channelState, statusMessage }] };
        ctx.openEditChannelModal('ch');
        assert.equal(field('channel-quality').value, '1080p60');
        assert.ok(field('channel-quality').options.some(option => option.value === '2160p60'));
        assert.equal(field('channel-quality-label').textContent, '最高画质');
        assert.equal(field('channel-quality-help').hidden, false);
        expectHint('');
        assert.equal(calls, 0);
    }
});

test('only an outstanding YouTube probe shows the fetching hint, including on empty results or failure', async () => {
    const { ctx, enter, expectHint } = editor();
    enter('youtube', liveUrl);
    for (const reply of [{ ok: true, json: async () => ({ qualities: ['720p60'] }) },
        { ok: true, json: async () => ({ qualities: [] }) }, { ok: false, status: 503 }]) {
        let respond;
        ctx.apiFetch = () => new Promise(resolve => { respond = resolve; });
        const pending = ctx.autoFetchChannelInfo(true);
        expectHint('获取中…');
        respond(reply);
        await pending;
        expectHint('');
    }
});

test('a stale response cannot overwrite the incomplete URL hint or another platform', async () => {
    const { ctx, enter, expectHint } = editor();
    let respond;
    ctx.apiFetch = () => new Promise(resolve => { respond = resolve; });
    for (const [platform, url, hint] of [['youtube', 'https://youtu.be/', '请补全链接'], ['huya', 'https://www.huya.com/test', '']]) {
        enter('youtube', liveUrl);
        const pending = ctx.autoFetchChannelInfo(true);
        expectHint('获取中…');
        enter(platform, url);
        respond({ ok: true, json: async () => ({ qualities: ['1080p60'] }) });
        await pending;
        expectHint(hint);
    }
});
