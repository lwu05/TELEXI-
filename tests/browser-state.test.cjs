const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const { randomUUID } = require('node:crypto');

function fixture(saved = null) {
  const nodes = new Map();
  const requests = [];
  const timers = new Map();
  let timerId = 0;
  function node(id) {
    if (!nodes.has(id)) nodes.set(id, {
      value: '', textContent: '', innerHTML: 'Gửi', hidden: false, disabled: false, checked: false,
      listeners: {}, classList: { add() {} },
      addEventListener(event, callback) { this.listeners[event] = callback; },
      setCustomValidity() {}, reportValidity() { return true; }, scrollIntoView() {},
      removeAttribute(name) { delete this[name]; }
    });
    return nodes.get(id);
  }
  for (const id of ['booking-form', 'contact-form']) {
    const form = node(id);
    form.action = id === 'booking-form' ? '/Booking/Create' : '/Booking/SendMessage';
    form.elements = Object.fromEntries(['CustomerName', 'PhoneNumber', 'PickupLocation', 'DropoffLocation',
      'ServiceType', 'timeOption', 'IsRoundTrip', 'IsAirport', 'IsStation', 'Website', 'Phone', 'Message']
      .map(name => [name, node(id + '-' + name)]));
    form.elements.CustomerName.value = 'Khách thử';
    form.elements.PhoneNumber.value = form.elements.Phone.value = '0901234567';
    form.elements.PickupLocation.value = 'Điểm đón';
    form.elements.DropoffLocation.value = 'Điểm đến';
    form.elements.ServiceType.value = '4-seater';
    form.elements.timeOption.value = 'now';
    form.querySelector = selector => selector.startsWith('button') ? node(id + '-submit') : { value: 'csrf' };
    form.reset = () => {};
  }
  const document = { hidden: false, listeners: {}, getElementById: node, querySelectorAll: () => [],
    addEventListener(event, callback) { this.listeners[event] = callback; } };
  const storage = new Map(saved ? [['telexi-current-trip', JSON.stringify(saved)]] : []);
  const context = {
    document, window: { telexiMap: { getPoints: () => ({}), reset() {} } }, crypto: { randomUUID },
    sessionStorage: { getItem: key => storage.get(key), setItem: (key, value) => storage.set(key, value), removeItem: key => storage.delete(key) },
    setTimeout(callback, delay) { const id = ++timerId; timers.set(id, { callback, delay }); return id; },
    clearTimeout: id => timers.delete(id), AbortController, Intl, Date, console,
    fetch(url, options) { return new Promise((resolve, reject) => requests.push({ url, options, resolve, reject })); }
  };
  vm.runInNewContext(fs.readFileSync('wwwroot/js/site.js', 'utf8'), context);
  return { node, requests, document, storage, timers };
}

const response = (status, data) => ({ ok: status >= 200 && status < 300, status,
  headers: { get: () => null }, text: async () => JSON.stringify(data) });
const settle = () => new Promise(resolve => setImmediate(resolve));
const submitEvent = { preventDefault() {} };

(async () => {
  const f = fixture();
  f.node('booking-form').listeners.submit(submitEvent);
  f.node('booking-form').listeners.submit(submitEvent);
  assert.equal(f.requests.length, 1);
  assert.equal(f.node('mobile-submit').disabled, true);
  f.requests[0].resolve(response(503, { message: 'Thử lại sau' }));
  await settle();
  assert.equal(f.node('mobile-submit').disabled, false);
  console.log('PASS Double submit is suppressed and mobile submit recovers after failure');

  f.node('pickup-time-wrap').hidden = false;
  f.node('pickup-time').required = true;
  f.node('contact-form').listeners.submit(submitEvent);
  f.requests[1].resolve(response(200, { success: true, message: 'Đã gửi' }));
  await settle();
  assert.equal(f.node('pickup-time-wrap').hidden, false);
  assert.equal(f.node('pickup-time').required, true);
  console.log('PASS Sending a contact message does not alter a scheduled booking form');

  const tracking = fixture({ code: 'TX261029ABCDEFGH', token: 'a'.repeat(43), savedAt: Date.now() });
  assert.equal(tracking.requests.length, 1);
  assert.equal(tracking.node('booking-confirmation').hidden, false);
  tracking.document.listeners.visibilitychange();
  assert.equal(tracking.requests.length, 1);
  tracking.requests[0].resolve(response(200, { state: 'assigned', assigned: true, canCancel: false,
    driver: { name: 'Lưu', vehicleType: 'SUV', licensePlate: '76A-12345', seatCount: 7, phoneNumber: '0901234567' } }));
  await settle();
  const previous = tracking.node('driver-status').textContent;
  assert.match(previous, /Lưu/);
  tracking.document.listeners.visibilitychange();
  tracking.requests[1].reject(new Error('offline'));
  await settle();
  assert.equal(tracking.node('driver-status').textContent, previous);
  assert.equal(tracking.node('driver-verification').hidden, false);
  assert.equal(tracking.timers.size, 1);
  console.log('PASS Reload restores tracking; a network outage preserves driver details without duplicate polling');

  tracking.document.listeners.visibilitychange();
  tracking.requests[2].resolve(response(200, { state: 'completed', assigned: true, canCancel: false,
    driver: { name: 'Lưu', vehicleType: 'SUV', licensePlate: '76A-12345' } }));
  await settle();
  assert.equal(tracking.storage.has('telexi-current-trip'), false);
  assert.equal(tracking.timers.size, 0);
  console.log('PASS Completion stops polling and removes the stored tracking token');

  const scheduled = fixture({ code: 'TX261029ABCDEFGH', token: 'a'.repeat(43), savedAt: Date.now() - 7 * 86400000 });
  assert.equal(scheduled.requests.length, 1);
  const expired = fixture({ code: 'TX261029ABCDEFGH', token: 'a'.repeat(43), savedAt: Date.now() - 33 * 86400000 });
  assert.equal(expired.requests.length, 0);
  assert.equal(expired.storage.has('telexi-current-trip'), false);
  console.log('PASS Tracking restores an advance booking and clears an expired tab receipt');
})().catch(error => { console.error(error); process.exitCode = 1; });
