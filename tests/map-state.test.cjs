const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const nodes = new Map(), requests = [], timers = new Map();
let nextTimer = 0;
function node(id) {
  if (!nodes.has(id)) nodes.set(id, {
    value: '', hidden: false, style: {}, dataset: {}, children: [], listeners: {},
    clientWidth: 500, clientHeight: 320, classList: { toggle() { return false; } },
    addEventListener(name, callback) { this.listeners[name] = callback; },
    setAttribute() {}, append() {}, replaceChildren() {},
    dispatchEvent(event) { this.listeners[event.type]?.(event); }
  });
  return nodes.get(id);
}
const form = node('booking-form');
form.querySelector = () => ({ value: 'csrf' });
form.querySelectorAll = () => [];
form.elements = Object.fromEntries(['PickupTime', 'ServiceType', 'timeOption', 'IsRoundTrip', 'IsAirport', 'IsStation']
  .map(name => [name, node(name)]));
form.elements.ServiceType.value = '4-seater';
const context = { window: {}, document: { getElementById: node, createElementNS: () => node('svg-path'),
  addEventListener() {}, querySelector: node },
  IntersectionObserver: class { observe() {} disconnect() {} }, ResizeObserver: class { observe() {} },
  setTimeout(callback, delay) { const id = ++nextTimer; timers.set(id, { callback, delay }); return id; },
  clearTimeout: id => timers.delete(id), requestAnimationFrame() {}, AbortController, Intl, Date,
  fetch(url, options) { return new Promise((resolve, reject) => requests.push({ url, options, resolve, reject })); }
};
const source = fs.readFileSync('wwwroot/js/map.js', 'utf8').replace(/\}\)\(\);\s*$/, 'window.testMap = { selectSuggestion, reversePoint }; })();');
vm.runInNewContext(source, context);
const location = (display, lat) => ({ ok: true, json: async () => ({ display, lat, lng: 108, proof: 'proof-' + lat }) });

(async () => {
  const first = context.window.testMap.selectSuggestion('pickup', { display: 'A', refId: 'first' });
  const second = context.window.testMap.selectSuggestion('pickup', { display: 'B', refId: 'second' });
  assert.equal(requests[0].options.signal.aborted, true);
  requests[1].resolve(location('Địa chỉ B', 16)); await second;
  requests[0].resolve(location('Địa chỉ A', 15)); await first;
  assert.equal(node('pickup-location').value, 'Địa chỉ B');
  assert.equal(context.window.telexiMap.getPoints().pickupPoint.lat, 16);
  console.log('PASS A slow first suggestion cannot overwrite the newer selected address');

  const pending = context.window.testMap.selectSuggestion('pickup', { display: 'C', refId: 'third' });
  node('pickup-location').value = 'Khách đã sửa địa chỉ';
  node('pickup-location').listeners.input();
  requests[2].resolve(location('Địa chỉ C', 17)); await pending;
  assert.equal(node('pickup-location').value, 'Khách đã sửa địa chỉ');
  assert.equal(context.window.telexiMap.getPoints().pickupPoint, null);
  console.log('PASS Typing a manual address invalidates pending coordinates and their proof');

  const reverse = context.window.testMap.reversePoint('pickup', { lat: 15, lng: 108 });
  node('dropoff-location').value = 'Điểm đến';
  node('swap-locations').listeners.click();
  requests[3].resolve(location('Tên vị trí cũ', 15)); await reverse;
  assert.equal(node('pickup-location').value, 'Điểm đến');
  console.log('PASS Swapping endpoints prevents an old reverse lookup from changing the route');

  const resetting = context.window.testMap.selectSuggestion('pickup', { display: 'D', refId: 'fourth' });
  context.window.telexiMap.reset();
  requests[4].resolve(location('Địa chỉ D', 18)); await resetting;
  assert.equal(context.window.telexiMap.getPoints().pickupPoint, null);
  assert.equal(timers.size, 0);
  console.log('PASS Reset cancels pending lookups and scheduled route/search requests');
})().catch(error => { console.error(error); process.exitCode = 1; });
