const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const nodes = new Map();
function node(id) {
  if (!nodes.has(id)) nodes.set(id, { id, value: '', hidden: false, disabled: false, required: false,
    listeners: {}, dataset: {}, attributes: {}, textContent: '',
    addEventListener(event, callback) { this.listeners[event] = callback; },
    setAttribute(name, value) { this.attributes[name] = value; },
    dispatchEvent(event) { this.listeners[event.type]?.(event); }, focus() { this.focused = true; } });
  return nodes.get(id);
}
let now = Date.parse('2026-10-29T23:58:00+07:00');
class Clock extends Date { static now() { return now; } }
const form = node('booking-form');
form.elements = { timeOption: { value: 'now' }, IsRoundTrip: node('roundtrip') };
form.elements.IsRoundTrip.checked = false;
form.querySelectorAll = () => [node('scheduled-radio'), node('now-radio')];
const after30 = node('after30'); after30.dataset.pickupDelay = '30';
const context = { Date: Clock, Intl, Event: class { constructor(type) { this.type = type; } }, window: {},
  document: { getElementById: node, querySelectorAll: () => [after30] } };
vm.runInNewContext(fs.readFileSync('wwwroot/js/booking-time.js', 'utf8'), context);
const { telexiTime: time, telexiSchedule: schedule } = context.window;

assert.equal(time.parse('2026-10-30', '09', '00'), Date.parse('2026-10-30T02:00:00Z'));
assert.equal(time.parse('2026-02-30', '09', '00'), null);
assert.equal(time.parse('2026-10-30', '24', '00'), null);
form.elements.timeOption.value = 'scheduled';
node('scheduled-radio').listeners.change();
assert.equal(node('pickup-date').value, '2026-10-30');
assert.equal(node('pickup-hour').value, '00');
assert.equal(node('pickup-minute').value, '30');
assert.equal(node('pickup-time').value, '2026-10-29T17:30:00.000Z');
assert.equal(schedule.validate(), true);
console.log('PASS Vietnam time is independent of browser timezone; a late-night shortcut crosses midnight correctly');

node('pickup-date').value = '2026-10-29';
assert.equal(schedule.validate(), false);
assert.equal(node('pickup-time-error').hidden, false);
node('pickup-tomorrow').listeners.click();
assert.equal(node('pickup-hour').value, '09');
assert.equal(schedule.validate(), true);
form.elements.IsRoundTrip.checked = true;
schedule.refresh();
assert.equal(node('return-time').value, '');
node('add-return-time').listeners.click();
assert.equal(schedule.validate(), true);
schedule.setDuration(180);
assert.equal(schedule.validate(), false);
assert.match(node('return-time-error').textContent, /thời gian di chuyển/);
node('return-hour').value = '12'; node('return-minute').value = '00';
assert.equal(schedule.validate(), true);
console.log('PASS Return time stays optional and cannot precede the estimated outbound arrival');

form.elements.timeOption.value = 'now'; node('now-radio').listeners.change();
assert.equal(node('pickup-time').value, '');
assert.equal(node('pickup-date').disabled, true);
node('clear-return-time').listeners.click();
assert.equal(node('return-time').value, '');
assert.equal(node('return-date').disabled, true);
form.elements.IsRoundTrip.checked = false;
schedule.reset();
assert.equal(node('return-time-wrap').hidden, true);
assert.equal(schedule.validate(), true);
console.log('PASS Switching to now or removing return time clears stale payload values and hidden required fields');
