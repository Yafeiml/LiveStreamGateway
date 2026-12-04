const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const app = new vm.Script(readFileSync(join(__dirname, '../../wwwroot/js/app.js'), 'utf8'));
const presets = ['auto', '2160p60', '1440p60', '1080p60', '1080p', '720p60', '720p', '480p'];

function qualityField() {
    const field = { replaceChildren(...options) { this.options = options; } };
    const context = vm.createContext({
        document: {
            addEventListener() {},
            getElementById(id) {
                assert.equal(id, 'channel-quality');
                return field;
            }
        },
        Option: class {
            constructor(text, value) {
                this.text = text;
                this.value = value;
            }
        }
    });
    app.runInContext(context);
    return { field, setQualities: context.setYoutubeQualities, label: context.youtubeQualityLabel };
}

test('an unprobed channel offers all seven presets and defaults to automatic', () => {
    const { field, setQualities } = qualityField();
    setQualities([], 'auto');
    assert.deepEqual(field.options.map(option => option.value), presets);
    assert.equal(field.value, 'auto');
    assert.deepEqual(field.options.map(option => option.text),
        ['自动（最高 4K60）', '4K60', '1440p60', '1080p60', '1080p', '720p60', '720p', '480p']);
});

test('an offline probe preserves a preset or a custom cap without an unavailable label', () => {
    const { field, setQualities } = qualityField();
    setQualities([], '720p', true);
    assert.deepEqual(field.options.map(option => option.value), presets);
    assert.equal(field.value, '720p');
    setQualities([], '540p50', true);
    assert.equal(field.value, '540p50');
    assert.equal(field.options.find(option => option.value === field.value).text, '540p50');
    assert.deepEqual(field.options.filter(option => option.value !== '540p50').map(option => option.value), presets);
});

test('a live probe replaces presets with the actual qualities and preserves the selected cap', () => {
    const { field, setQualities } = qualityField();
    setQualities([], '1080p');
    setQualities(['720p60', '480p', '480p'], field.value, true);
    assert.deepEqual(field.options.map(option => option.value), ['auto', '1080p', '720p60', '480p']);
    assert.equal(field.options[1].text, '1080p（当前未提供）');
    assert.equal(field.value, '1080p');
    setQualities(['1080p', '720p60'], field.value, true);
    assert.deepEqual(field.options.map(option => option.value), ['auto', '1080p', '720p60']);
    assert.equal(field.options[1].text, '1080p');
    assert.equal(field.value, '1080p');
});

test('2160p, 2160p50 and 2160p60 use 4K labels while retaining their original option values', () => {
    const { field, setQualities, label } = qualityField();
    assert.equal(label('2160P50'), '4K50');
    const qualities = ['2160p', '2160p50', '2160p60'];
    for (const selected of qualities) {
        setQualities(qualities, selected, true);
        assert.deepEqual(field.options.map(option => [option.value, option.text]), [
            ['auto', '自动（最高 4K60）'],
            ['2160p', '4K'], ['2160p50', '4K50'], ['2160p60', '4K60']
        ]);
        assert.equal(field.value, selected);
    }
});

function renderCard(overrides) {
    const context = vm.createContext({ document: { addEventListener() {} } });
    app.runInContext(context);
    return context.createChannelCardHtml({
        id: 'sample', name: '测试频道', platform: 'youtube', url: 'https://www.youtube.com/@sample/live',
        enable: true, channelState: 'Streaming', isLive: true, quality: '2160p60', ...overrides
    });
}

function qualityRow(card) {
    const match = card.match(/<span class="info-label">画质<\/span>([\s\S]*?)<\/div>/);
    assert.ok(match, 'missing quality row');
    return { html: match[1], text: match[1].replace(/<[^>]+>/g, '').trim() };
}

test('every platform has the same four card detail rows', () => {
    for (const platform of ['huya', 'douyu', 'bilibili', 'youtube']) {
        const card = renderCard({ platform, quality: platform === 'youtube' ? '2160p60' : 'OD',
            actualQuality: '1080p60', performanceFallback: true });
        assert.deepEqual([...card.matchAll(/<span class="info-label">([^<]*)<\/span>/g)].map(m => m[1]),
            ['频道 ID', '画质', 'Cookie', '来源'], platform);
        if (platform !== 'youtube') assert.equal(qualityRow(card).text, 'OD（原画）');
    }
});

test('standard quality codes use the editor labels regardless of case and default to original quality', () => {
    const samples = [
        ['OD', 'OD（原画）'], ['BD', 'BD（蓝光）'], ['HD', 'HD（超清）'], ['SD', 'SD（高清）'],
        ['od', 'OD（原画）'], ['bD', 'BD（蓝光）'], ['Hd', 'HD（超清）'], ['sd', 'SD（高清）'],
        ['', 'OD（原画）'], [null, 'OD（原画）'], [undefined, 'OD（原画）']
    ];
    for (const [quality, expected] of samples) {
        const row = qualityRow(renderCard({ platform: 'huya', quality }));
        assert.equal(row.text, expected);
    }
    assert.equal(qualityRow(renderCard({ platform: 'youtube', quality: 'OD' })).text, '自动');
});

test('custom quality labels preserve case and escape HTML when rendered on a channel card', () => {
    const row = qualityRow(renderCard({ platform: 'douyu', quality: 'Custom-A & <b>"Master"</b>' }));
    assert.equal(row.text, 'Custom-A &amp; &lt;b&gt;&quot;Master&quot;&lt;/b&gt;');
});

test('sleeping, offline and unmeasured YouTube cards show only the selected cap', () => {
    for (const channelState of ['Sleeping', 'Offline']) {
        const row = qualityRow(renderCard({ channelState, isLive: false, actualQuality: '1080p60', performanceFallback: true }));
        assert.equal(row.text, '4K60');
        assert.doesNotMatch(row.html, /quality-fallback/);
    }
    const row = qualityRow(renderCard({ quality: 'auto', actualQuality: null, performanceFallback: true }));
    assert.equal(row.text, '自动');
    assert.doesNotMatch(row.html, /quality-fallback/);
});

test('YouTube cards combine the cap with a measured output only when it adds information', () => {
    const cases = [
        ['2160p60', '2160p60', '4K60'],
        ['2160p', '2160p', '4K'],
        ['auto', '2160p60', '自动（4K60）'],
        ['auto', '2160p50', '自动（4K50）'],
        ['2160p60', '1080p60', '4K60（实际 1080p60）'],
        ['1080p60', '1080p60', '1080p60']
    ];
    for (const [quality, actualQuality, expected] of cases) {
        const row = qualityRow(renderCard({ quality, actualQuality, performanceFallback: false }));
        assert.equal(row.text, expected);
        assert.doesNotMatch(row.html, /quality-fallback/);
    }
});

test('YouTube highlights only the performance fallback note and escapes the full reason in its tooltip', () => {
    const reason = '出片速度低于实时，已切换至 1080p60（"测试" & <备注>）';
    for (const [quality, expected] of [['auto', '自动（回退 1080p60）'], ['2160p60', '4K60（回退 1080p60）']]) {
        const row = qualityRow(renderCard({ quality, actualQuality: '1080p60', performanceFallback: true,
            performanceFallbackReason: reason }));
        assert.equal(row.text, expected);
        assert.match(row.html, /<span\b[^>]*class="[^"]*\bquality-fallback\b[^"]*"[^>]*>（回退 1080p60）<\/span>/);
        assert.match(row.html, /title="出片速度低于实时，已切换至 1080p60（&quot;测试&quot; &amp; &lt;备注&gt;）"/);
    }
});
