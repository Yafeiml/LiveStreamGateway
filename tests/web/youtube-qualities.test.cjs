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
    return { field, setQualities: context.setYoutubeQualities };
}

test('an unprobed channel offers all seven presets and defaults to automatic', () => {
    const { field, setQualities } = qualityField();
    setQualities([], 'auto');
    assert.deepEqual(field.options.map(option => option.value), presets);
    assert.equal(field.value, 'auto');
    assert.equal(field.options[0].text, '自动（最高 4K60，按源回退）');
    assert.equal(field.options[1].text, '2160p60 4K');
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
    assert.equal(field.options[1].text, '1080p HD（当前未提供）');
    assert.equal(field.value, '1080p');
    setQualities(['1080p', '720p60'], field.value, true);
    assert.deepEqual(field.options.map(option => option.value), ['auto', '1080p', '720p60']);
    assert.equal(field.options[1].text, '1080p HD');
    assert.equal(field.value, '1080p');
});
