(() => {
  const minute = 60000;
  const day = 24 * 60 * minute;
  const vietnamOffset = 7 * 60 * minute;
  const local = value => new Date(value + vietnamOffset).toISOString().slice(0, 16);
  const parse = (date, hour, minutes) => {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(date) || !/^\d{2}$/.test(hour) || !/^\d{2}$/.test(minutes)) return null;
    const text = `${date}T${hour}:${minutes}`;
    const value = Date.parse(`${text}:00+07:00`);
    return Number.isFinite(value) && local(value) === text ? value : null;
  };
  const format = value => new Intl.DateTimeFormat('vi-VN', {
    weekday: 'short', day: '2-digit', month: '2-digit', year: 'numeric',
    hour: '2-digit', minute: '2-digit', timeZone: 'Asia/Ho_Chi_Minh'
  }).format(new Date(value));
  const returnMinimum = (pickup, now, duration) => (pickup ?? now) + Math.max(30, duration || 0) * minute;
  // Share explicit UTC+7 conversion with the form; never infer the visitor's computer timezone.
  window.telexiTime = { local, parse, returnMinimum };
  const form = document.getElementById('booking-form');
  if (!form) return;
  const controls = kind => ({
    date: document.getElementById(`${kind}-date`), hour: document.getElementById(`${kind}-hour`),
    minute: document.getElementById(`${kind}-minute`), value: document.getElementById(`${kind}-time`),
    summary: document.getElementById(`${kind}-time-summary`), error: document.getElementById(`${kind}-time-error`)
  });
  const pickup = controls('pickup');
  const back = controls('return');
  const pickupWrap = document.getElementById('pickup-time-wrap');
  const returnWrap = document.getElementById('return-time-wrap');
  const returnFields = document.getElementById('return-time-fields');
  const addReturn = document.getElementById('add-return-time');
  let returnSelected = false;
  let duration = null;

  const read = controls => parse(controls.date.value, controls.hour.value, controls.minute.value);
  const enabled = (controls, value) => {
    for (const field of [controls.date, controls.hour, controls.minute]) field.disabled = !value;
    controls.date.required = value;
  };
  const set = (controls, value) => {
    const text = local(Math.ceil(value / (5 * minute)) * 5 * minute);
    controls.date.value = text.slice(0, 10);
    controls.hour.value = text.slice(11, 13);
    controls.minute.value = text.slice(14, 16);
  };
  function showError(controls, message) {
    controls.error.textContent = message;
    controls.error.hidden = !message;
    for (const field of [controls.date, controls.hour, controls.minute]) {
      field.setAttribute('aria-invalid', message ? 'true' : 'false');
      field.setAttribute('aria-describedby', controls.error.id);
    }
  }
  function refresh(focusError = false) {
    const now = Date.now();
    const scheduled = form.elements.timeOption.value === 'scheduled';
    const roundTrip = form.elements.IsRoundTrip.checked;
    if (!roundTrip) returnSelected = false;
    pickupWrap.hidden = !scheduled;
    returnWrap.hidden = !roundTrip;
    document.getElementById('round-trip-note').hidden = !roundTrip;
    returnFields.hidden = !returnSelected;
    addReturn.hidden = returnSelected;
    enabled(pickup, scheduled);
    enabled(back, roundTrip && returnSelected);
    pickup.date.min = local(now + 5 * minute).slice(0, 10);
    pickup.date.max = back.date.max = local(now + 30 * day).slice(0, 10);
    const pickupAt = scheduled ? read(pickup) : null;
    const minimum = returnMinimum(pickupAt, now, duration);
    back.date.min = local(minimum).slice(0, 10);
    const returnAt = roundTrip && returnSelected ? read(back) : null;
    const previousPickup = pickup.value.value;
    pickup.value.value = pickupAt == null ? '' : new Date(pickupAt).toISOString();
    back.value.value = returnAt == null ? '' : new Date(returnAt).toISOString();
    pickup.summary.textContent = pickupAt == null ? '' : `Đón bạn: ${format(pickupAt)}`;
    back.summary.textContent = returnAt == null ? '' : `Chiều về: ${format(returnAt)}`;
    const pickupError = !scheduled ? '' : pickupAt == null ? 'Vui lòng chọn ngày và giờ đón.'
      : pickupAt < now + 5 * minute ? 'Hãy chọn giờ đón sau ít nhất 5 phút hoặc chuyển sang Đi ngay.'
      : pickupAt > now + 30 * day ? 'Bạn có thể hẹn giờ trong vòng 30 ngày tới.' : '';
    const returnError = !roundTrip || !returnSelected ? '' : returnAt == null ? 'Vui lòng chọn đủ ngày và giờ về, hoặc để tài xế xác nhận.'
      : returnAt < minimum ? `Giờ về sớm nhất: ${format(minimum)}${duration > 30 ? ' (theo thời gian di chuyển lượt đi)' : ' (sau giờ đón ít nhất 30 phút)'}.`
      : returnAt > now + 30 * day ? 'Giờ về cần nằm trong vòng 30 ngày tới.' : '';
    showError(pickup, pickupError);
    showError(back, returnError);
    if (previousPickup !== pickup.value.value) pickup.value.dispatchEvent(new Event('change', { bubbles: true }));
    if (focusError && (pickupError || returnError)) (pickupError ? pickup : back).date.focus();
    return !pickupError && !returnError;
  }
  for (const group of [pickup, back])
    for (const field of [group.date, group.hour, group.minute]) field.addEventListener('change', () => refresh());
  form.querySelectorAll('[name="timeOption"]').forEach(input => input.addEventListener('change', () => {
    if (form.elements.timeOption.value === 'scheduled' && read(pickup) == null) set(pickup, Date.now() + 30 * minute);
    refresh();
  }));
  form.elements.IsRoundTrip.addEventListener('change', () => refresh());
  document.querySelectorAll('[data-pickup-delay]').forEach(button => button.addEventListener('click', () => {
    set(pickup, Date.now() + Number(button.dataset.pickupDelay) * minute);
    refresh();
  }));
  document.getElementById('pickup-tomorrow').addEventListener('click', () => {
    set(pickup, parse(local(Date.now() + day).slice(0, 10), '09', '00'));
    refresh();
  });
  addReturn.addEventListener('click', () => {
    returnSelected = true;
    const pickupAt = form.elements.timeOption.value === 'scheduled' ? read(pickup) : null;
    set(back, returnMinimum(pickupAt, Date.now(), duration) + 30 * minute);
    refresh();
    back.date.focus();
  });
  document.getElementById('clear-return-time').addEventListener('click', () => { returnSelected = false; refresh(); });
  window.telexiSchedule = {
    refresh, validate: () => refresh(true),
    setDuration(value) { duration = Number.isFinite(value) && value > 0 ? value : null; refresh(); },
    reset() { returnSelected = false; duration = null; pickup.date.value = back.date.value = ''; refresh(); }
  };
  refresh();
})();
