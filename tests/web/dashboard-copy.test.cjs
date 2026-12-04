const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const webroot = join(__dirname, '../../wwwroot');
const html = readFileSync(join(webroot, 'index.html'), 'utf8');
const js = readFileSync(join(webroot, 'js/app.js'), 'utf8');
const plain = markup => markup.replace(/<[^>]*>/g, '').trim();

function button(id) {
    return html.match(new RegExp(`<button\\b[^>]*id="${id}"[^>]*>([\\s\\S]*?)</button>`))[1];
}

test('dashboard navigation uses the approved labels and four decorative outline icons', () => {
    for (const [id, label] of Object.entries({
        'btn-copy-m3u': '复制 M3U', 'btn-playback-security': '播放令牌',
        'btn-change-password': '修改密码', 'btn-logout': '退出'
    })) {
        const body = button(id);
        assert.equal(plain(body), label);
        const svg = body.match(/<svg\b[^>]*>/)[0];
        for (const attr of ['width="15"', 'height="15"', 'fill="none"', 'stroke="currentColor"', 'aria-hidden="true"']) {
            assert.ok(svg.includes(attr), id + ' ' + attr);
        }
    }
    assert.match(html, /id="btn-copy-m3u"[^>]*title="复制 Jellyfin \/ IPTV 订阅地址"/);
    assert.match(html, /class="sub-title">多平台直播流中继网关</);
    assert.match(html, /id="server-status-text">运行中</);
    assert.deepEqual([...html.matchAll(/class="stat-label">([^<]+)</g)].map(m => m[1]),
        ['推流中 / 总频道', '运行时长', '访问地址', '平台 Cookie']);
    assert.equal(plain(button('btn-manage-cookies')), 'Cookie 管理');
    assert.equal(plain(button('btn-add-channel')), '添加频道');
    assert.doesNotMatch(html + js, /[🔑🔐🔍💾✨⚠🌐✏🟢🔴⚪🐯🐬📺▶]/u);
});

test('channel and management dialogs retain the approved captions, options and descriptions', () => {
    for (const [id, placeholder] of Object.entries({
        'channel-url': '粘贴虎牙、斗鱼、B站或 YouTube 链接', 'youtube-title-filter': '如 [A] 或 [B]，留空匹配任意直播',
        'channel-name': '如 虎牙-CS赛事', 'channel-id': '如 huya_eslcs', 'input-custom-host': '如 192.168.10.2'
    })) {
        assert.ok(html.match(new RegExp(`<input\\b[^>]*id="${id}"[^>]*>`))[0].includes(`placeholder="${placeholder}"`), id);
    }
    const quality = html.match(/<select id="channel-quality"[^>]*>([\s\S]*?)<\/select>/)[1];
    assert.deepEqual([...quality.matchAll(/<option value="([^"]+)">([^<]+)</g)].map(m => m.slice(1)),
        [['OD', 'OD（原画）'], ['BD', 'BD（蓝光）'], ['HD', 'HD（超清）'], ['SD', 'SD（高清）']]);
    for (const [key, name] of Object.entries({ huya: '虎牙', douyu: '斗鱼', bilibili: 'B站', youtube: 'YouTube' })) {
        const badge = html.match(new RegExp(`class="platform-badge-tag ${key}">([\\s\\S]*?)</span>`))[1];
        assert.equal(plain(badge), name);
        assert.ok(badge.includes(`href="#platform-icon-${key}"`));
    }
    for (const [id, label] of Object.entries({
        'btn-auto-fetch': '自动识别', 'btn-save-channel': '保存', 'btn-save-password': '保存',
        'btn-save-host': '保存', 'btn-rotate-playback-token': '更换令牌', 'btn-copy-secure-m3u': '复制',
        'btn-copy-stream-url': '复制', 'btn-import-youtube': '导入 cookies.txt'
    })) assert.equal(plain(button(id)), label);
    const textNodes = new Set(html.split(/<[^>]+>/).map(node => node.trim()));
    for (const text of [
        '频道列表', '添加频道', 'Cookie 管理', '直播试播', '首次使用引导', '访问地址设置', '启用播放令牌',
        'M3U 订阅地址', '播放地址', '12 位以上', '当前密码', '确认密码',
        '各平台 Cookie 自动绑定到对应频道；YouTube 默认匿名播放，可按需配置。',
        '粘贴请求头中的 Cookie 内容，支持带 Cookie: 前缀。',
        '设置本机局域网 IP 或域名后，M3U 与直播流地址将自动使用该地址，便于电视、Jellyfin 和手机访问。',
        '播放令牌独立于管理登录，退出或修改管理密码不会中断 Jellyfin 播放。',
        '关闭后播放地址不再校验令牌，仅建议纯内网环境使用。',
        '更换令牌后，旧的带令牌 M3U 与播放地址会立即失效。',
        '修改后其他设备上的管理登录会立即失效。'
    ]) assert.ok(textNodes.has(text), text);
});

test('card status and action tooltips use the approved short labels', () => {
    const context = vm.createContext({ document: { addEventListener() {} } });
    vm.runInContext(js, context);
    const render = changes => context.createChannelCardHtml({
        id: 'fixture', platform: 'youtube', enable: true, hlsUrl: '/live/fixture/stream.m3u8', ...changes
    });
    for (const [channelState, statusMessage, label] of [
        ['Streaming', '', '推流中'], ['Sleeping', '', '休眠中'], ['Offline', '', '未开播'], ['Offline', '已预约', '已预约'],
        ['Ended', '', '已结束'], ['Checking', '', '启动中'], ['Starting', '', '启动中'], ['Error', '启动失败', '异常']
    ]) {
        const card = render({ channelState, statusMessage });
        assert.ok(card.includes('>' + label + '</span>'), channelState);
    }
    assert.ok(render({ enable: false }).includes('>已停用</span>'));
    for (const [state, title] of [['Sleeping', '唤醒并试播'], ['Offline', '试播']]) {
        const card = render({ channelState: state });
        for (const value of [title, '重启', '编辑', '删除']) assert.ok(card.includes(`title="${value}"`), value);
    }
});
