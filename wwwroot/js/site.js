(() => {
  const bookingForm = document.getElementById('booking-form');
  const contactForm = document.getElementById('contact-form');
  const pickupWrap = document.getElementById('pickup-time-wrap');
  const pickupInput = document.getElementById('pickup-time');
  const returnWrap = document.getElementById('return-time-wrap');
  const returnInput = document.getElementById('return-time');
  const roundTripNote = document.getElementById('round-trip-note');
  let bookingRequestId = crypto.randomUUID();
  let statusTimer = null;
  let trackedBooking = null;
  const cancelBookingButton = document.getElementById('cancel-booking');
  const cancelBookingResult = document.getElementById('cancel-booking-result');
  const submitting = new WeakSet();
  const trackingKey = 'telexi-current-trip';

  async function request(url, options, timeout = 15000) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeout);
    try {
      const response = await fetch(url, { ...options, signal: controller.signal });
      const body = await response.text();
      return { ok: response.ok, status: response.status, headers: response.headers, json: async () => JSON.parse(body) };
    }
    finally { clearTimeout(timer); }
  }

  function rememberTrip(booking) {
    try {
      if (booking) sessionStorage.setItem(trackingKey, JSON.stringify({ code: booking.code, token: booking.token, savedAt: Date.now() }));
      else sessionStorage.removeItem(trackingKey);
    } catch { /* Tracking still works when browser storage is unavailable. */ }
  }

  async function refreshDriverStatus() {
    const booking = trackedBooking;
    if (!booking || booking.inFlight) return;
    clearTimeout(statusTimer);
    booking.inFlight = true;
    let nextDelay = document.hidden ? 30000 : 10000;
    try {
      if (!document.hidden) {
        const response = await request('/Booking/Status', {
          method: 'POST', credentials: 'same-origin',
          headers: {
            'Content-Type': 'application/json',
            'RequestVerificationToken': bookingForm.querySelector('input[name="__RequestVerificationToken"]').value
          },
          body: JSON.stringify({ code: booking.code, token: booking.token })
        });
        if (response.status === 429) nextDelay = Math.min(600000, Math.max(10000, (Number(response.headers.get('Retry-After')) || 30) * 1000));
        if (!response.ok) throw new Error('Status unavailable');
        const status = await response.json();
        if (trackedBooking !== booking) return;
        booking.failures = 0;
        booking.hasStatus = true;
        cancelBookingButton.hidden = !status.canCancel;
        if (status.state === 'cancelled') {
          document.getElementById('driver-status').textContent = 'Bạn đã hủy yêu cầu đặt xe. Cuốc này đã đóng.';
          document.getElementById('driver-verification').hidden = true;
          trackedBooking = null;
          rememberTrip(null);
          return;
        }
        if (status.assigned && status.driver) {
          const tripProgress = status.state === 'completed'
            ? 'Tài xế đã báo hoàn tất cả chuyến. Cảm ơn bạn đã đi cùng Telexi.'
            : status.state === 'ontrip'
              ? 'Tài xế đã báo đón khách. Chúc bạn có chuyến đi thuận lợi.'
              : status.etaAt
                ? `Tài xế dự kiến đến lúc ${new Intl.DateTimeFormat('vi-VN', { hour: '2-digit', minute: '2-digit', timeZone: 'Asia/Ho_Chi_Minh' }).format(new Date(status.etaAt))}. Nếu cần thay đổi, hãy gọi tài xế.`
                : null;
          document.getElementById('driver-status').textContent =
            `Tài xế ${status.driver.name} đã nhận cuốc. Xe ${status.driver.vehicleType}${status.driver.seatCount ? ` (${status.driver.seatCount} chỗ)` : ''}, biển số ${status.driver.licensePlate}. ` +
            (tripProgress || (status.driverReportedCall
              ? 'Tài xế đã báo đã gọi bạn. Nếu bạn chưa nhận được cuộc gọi, hãy gọi hotline Telexi để kiểm tra.'
              : status.contactOverdue
                ? `Đã quá 5 phút chưa có xác nhận gọi từ tài xế. ${status.operatorAlertSent ? 'Quản trị đã được báo qua Telegram. ' : ''}Bạn có thể gọi hotline ngay.`
                : 'Tài xế sẽ liên hệ để xác nhận chuyến và giá.'));
          const driverPhone = document.getElementById('driver-phone');
          const phoneLabel = document.getElementById('driver-phone-label');
          if (status.driver.phoneNumber) {
            driverPhone.textContent = status.driver.phoneNumber;
            driverPhone.href = `tel:${status.driver.phoneNumber}`;
            driverPhone.hidden = false;
            phoneLabel.textContent = 'Số tài xế: ';
          } else {
            driverPhone.hidden = true;
            phoneLabel.textContent = 'Chưa có số tài xế được xác minh';
          }
          document.getElementById('driver-verification').hidden = false;
          nextDelay = status.state === 'ontrip' ? 30000 : 15000;
          if (status.state === 'completed') { trackedBooking = null; rememberTrip(null); return; }
        } else {
          document.getElementById('driver-verification').hidden = true;
          document.getElementById('driver-phone').removeAttribute('href');
          document.getElementById('driver-status').textContent = status.notificationNeedsHelp
            ? 'Thông báo tới tài xế đang gián đoạn. Vui lòng gọi hotline Telexi 0799332390 và đọc mã đơn để được hỗ trợ.'
            : status.needsHelp
            ? 'Đã chờ 5 phút mà chưa có tài xế nhận cuốc. Vui lòng gọi hotline Telexi 0799332390 và đọc mã đơn để được sắp xếp xe.'
            : status.reassigning
              ? 'Tài xế trước không thể đón. Telexi đang giao lại cuốc cho tài xế khác; trang này sẽ tự cập nhật.'
              : status.notificationPending
                ? 'Đã lưu yêu cầu, đang chuyển thông báo tới tài xế. Trang này sẽ tự cập nhật.'
                : 'Đang chờ tài xế nhận cuốc. Trang này sẽ tự cập nhật.';
        }
      }
    } catch {
      booking.failures = (booking.failures || 0) + 1;
      nextDelay = Math.max(nextDelay, Math.min(60000, 10000 * 2 ** Math.min(booking.failures, 3)));
      if (trackedBooking === booking && !booking.hasStatus)
        document.getElementById('driver-status').textContent = 'Đang chờ cập nhật tài xế. Bạn có thể gọi hotline nếu cần gấp.';
    } finally {
      booking.inFlight = false;
      if (trackedBooking === booking) statusTimer = setTimeout(refreshDriverStatus, nextDelay);
    }
  }

  function trackBooking(code, token, driverNotificationSent) {
    clearTimeout(statusTimer);
    document.getElementById('driver-verification').hidden = true;
    trackedBooking = code && token ? { code, token } : null;
    rememberTrip(trackedBooking);
    cancelBookingResult.textContent = '';
    cancelBookingButton.hidden = !trackedBooking;
    document.getElementById('driver-status').textContent = trackedBooking
      ? 'Đang chờ tài xế nhận cuốc. Trang này sẽ tự cập nhật.'
      : 'Chưa có tài xế nhận thông báo qua Telegram. Vui lòng gọi hotline và đọc mã đơn nếu cần hỗ trợ.';
    if (trackedBooking) refreshDriverStatus();
  }

  cancelBookingButton.addEventListener('click', async () => {
    const booking = trackedBooking;
    if (!booking) return;
    cancelBookingButton.disabled = true;
    cancelBookingResult.textContent = '';
    try {
      const response = await request('/Booking/Cancel', {
        method: 'POST', credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json',
          'RequestVerificationToken': bookingForm.querySelector('input[name="__RequestVerificationToken"]').value },
        body: JSON.stringify({ code: booking.code, token: booking.token })
      });
      const data = await response.json().catch(() => ({}));
      if (trackedBooking !== booking) return;
      if (!response.ok) {
        cancelBookingResult.textContent = data.message || 'Chưa thể hủy yêu cầu. Vui lòng thử lại hoặc gọi hotline.';
        if (response.status === 409) { clearTimeout(statusTimer); await refreshDriverStatus(); }
        return;
      }
      clearTimeout(statusTimer);
      trackedBooking = null;
      rememberTrip(null);
      cancelBookingButton.hidden = true;
      document.getElementById('driver-verification').hidden = true;
      document.getElementById('driver-status').textContent = data.message;
    } catch {
      cancelBookingResult.textContent = 'Kết nối bị gián đoạn. Hãy kiểm tra lại trạng thái trước khi gửi yêu cầu mới.';
    } finally { cancelBookingButton.disabled = false; }
  });

  function validMobile(value) {
    let phone = value.replace(/[ .()\-]/g, '');
    if (phone.startsWith('+84')) phone = '0' + phone.slice(3);
    else if (phone.startsWith('84')) phone = '0' + phone.slice(2);
    return /^(?:03[2-9]|05[2689]|07[06789]|08[1-9]|09[0-9])[0-9]{7}$/.test(phone);
  }

  function updateRoundTrip() {
    const selected = bookingForm.elements.IsRoundTrip.checked;
    returnWrap.hidden = !selected;
    roundTripNote.hidden = !selected;
    if (!selected) returnInput.value = '';
    window.telexiSchedule?.refresh();
  }
  bookingForm.elements.IsRoundTrip.addEventListener('change', updateRoundTrip);

  async function submit(form, resultId, payload, onSuccess) {
    if (submitting.has(form)) return;
    submitting.add(form);
    const result = document.getElementById(resultId);
    const button = form.querySelector('button[type="submit"]');
    const original = button.innerHTML;
    result.textContent = '';
    result.className = 'form-result';
    button.disabled = true;
    const mobileButton = document.getElementById('mobile-submit');
    if (form === bookingForm) mobileButton.disabled = true;
    button.textContent = 'Đang gửi...';
    try {
      const response = await request(form.action, {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          'Content-Type': 'application/json',
          'RequestVerificationToken': form.querySelector('input[name="__RequestVerificationToken"]').value
        },
        body: JSON.stringify(payload)
      }, 45000);
      const data = await response.json().catch(() => ({}));
      if (!response.ok || !data.success) throw new Error(data.message || 'Chưa gửi được yêu cầu. Vui lòng thử lại hoặc gọi hotline.');
      result.textContent = onSuccess
        ? data.driverNotificationSent === false ? data.message : ''
        : data.bookingCode ? `${data.message} Mã đơn: ${data.bookingCode}` : data.message;
      result.classList.add('success');
      form.reset();
      if (form === bookingForm) {
        pickupWrap.hidden = true;
        pickupInput.required = false;
        window.telexiSchedule?.reset();
      }
      onSuccess?.(data);
    } catch (error) {
      result.textContent = error.name === 'AbortError'
        ? 'Kết nối chậm. Giữ nguyên thông tin và thử lại để kiểm tra yêu cầu cũ, hoặc gọi hotline trước khi đặt cuốc khác.'
        : error.message || 'Có lỗi kết nối. Vui lòng thử lại.';
      result.classList.add('error');
    } finally {
      button.disabled = false;
      button.innerHTML = original;
      if (form === bookingForm) mobileButton.disabled = false;
      submitting.delete(form);
    }
  }

  bookingForm.addEventListener('submit', event => {
    event.preventDefault();
    if (window.telexiSchedule && !window.telexiSchedule.validate()) return;
    if (!bookingForm.reportValidity()) return;
    const phone = bookingForm.elements.PhoneNumber;
    if (!validMobile(phone.value)) {
      phone.setCustomValidity('Vui lòng nhập số di động Việt Nam hợp lệ.');
      phone.reportValidity();
      phone.setCustomValidity('');
      return;
    }
    const scheduled = bookingForm.elements.timeOption.value === 'scheduled';
    const pickupTime = scheduled ? new Date(pickupInput.value) : null;
    if (scheduled && (!pickupTime || Number.isNaN(pickupTime.getTime()))) {
      pickupInput.setCustomValidity('Vui lòng chọn ngày giờ đón hợp lệ.');
      pickupInput.reportValidity();
      pickupInput.setCustomValidity('');
      return;
    }
    const roundTrip = bookingForm.elements.IsRoundTrip.checked;
    const returnTime = roundTrip && returnInput.value ? new Date(returnInput.value) : null;
    if (returnTime && (Number.isNaN(returnTime.getTime())
      || returnTime.getTime() < (pickupTime ?? new Date()).getTime() + 30 * 60 * 1000)) {
      returnInput.setCustomValidity('Giờ về phải sau giờ đón ít nhất 30 phút.');
      returnInput.reportValidity();
      returnInput.setCustomValidity('');
      return;
    }
    const pickupLocation = bookingForm.elements.PickupLocation.value.trim();
    const dropoffLocation = bookingForm.elements.DropoffLocation.value.trim();
    submit(bookingForm, 'booking-result', {
      CustomerName: bookingForm.elements.CustomerName.value.trim(),
      PhoneNumber: bookingForm.elements.PhoneNumber.value.trim(),
      PickupLocation: pickupLocation,
      DropoffLocation: dropoffLocation,
      ServiceType: bookingForm.elements.ServiceType.value,
      PickupTime: scheduled ? pickupTime.toISOString() : null,
      ReturnTime: returnTime ? returnTime.toISOString() : null,
      ...window.telexiMap.getPoints(),
      IsRoundTrip: roundTrip,
      IsAirport: bookingForm.elements.IsAirport.checked,
      IsStation: bookingForm.elements.IsStation.checked,
      RequestId: bookingRequestId,
      Website: bookingForm.elements.Website.value
    }, data => {
      bookingRequestId = crypto.randomUUID();
      window.telexiMap.reset();
      const confirmation = document.getElementById('booking-confirmation');
      document.getElementById('confirmation-details').textContent = `Mã đơn của bạn: ${data.bookingCode || 'đang xử lý'}.`;
      const trip = document.getElementById('confirmation-trip');
      trip.hidden = !roundTrip;
      if (roundTrip) {
        const returnLabel = returnTime
          ? new Intl.DateTimeFormat('vi-VN', { dateStyle: 'short', timeStyle: 'short', timeZone: 'Asia/Ho_Chi_Minh' }).format(returnTime)
          : 'chưa chọn giờ về';
        const km = value => new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 }).format(value);
        document.getElementById('confirmation-outbound').textContent = `${pickupLocation} → ${dropoffLocation}`;
        document.getElementById('confirmation-return').textContent = `${dropoffLocation} → ${pickupLocation}`;
        document.getElementById('confirmation-return-time').textContent = returnLabel;
        document.getElementById('confirmation-total-distance').textContent = data.totalDistanceKm != null
          ? `${km(data.totalDistanceKm)} km` : 'Chưa đủ dữ liệu';
        document.getElementById('confirmation-distance-breakdown').textContent = data.distanceKm != null && data.returnDistanceKm != null
          ? `Lượt đi ${km(data.distanceKm)} km · Lượt về ${km(data.returnDistanceKm)} km`
          : 'Tài xế sẽ xác nhận quãng đường hai chiều.';
      }
      updateRoundTrip();
      confirmation.hidden = false;
      trackBooking(data.bookingCode, data.statusToken,
        data.driverNotificationPending ? true : data.driverNotificationSent);
      confirmation.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    });
  });

  contactForm.addEventListener('submit', event => {
    event.preventDefault();
    if (!contactForm.reportValidity()) return;
    const phone = contactForm.elements.Phone;
    if (!validMobile(phone.value)) {
      phone.setCustomValidity('Vui lòng nhập số di động Việt Nam hợp lệ.');
      phone.reportValidity();
      phone.setCustomValidity('');
      return;
    }
    submit(contactForm, 'contact-result', {
      Phone: contactForm.elements.Phone.value.trim(),
      Message: contactForm.elements.Message.value.trim() || null,
      Website: contactForm.elements.Website.value
    });
  });

  document.getElementById('mobile-submit').addEventListener('click', () => {
    bookingForm.scrollIntoView({ behavior: 'smooth', block: 'start' });
    bookingForm.requestSubmit();
  });

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && trackedBooking && !trackedBooking.inFlight) refreshDriverStatus();
  });
  try {
    const saved = JSON.parse(sessionStorage.getItem(trackingKey) || 'null');
    if (saved && /^TX[A-Z0-9]{14,20}$/.test(saved.code) && /^[A-Za-z0-9_-]{43}$/.test(saved.token)
      && Number.isFinite(saved.savedAt) && saved.savedAt <= Date.now()
      && Date.now() - saved.savedAt < 32 * 24 * 60 * 60 * 1000) {
      document.getElementById('booking-confirmation').hidden = false;
      document.getElementById('confirmation-details').textContent = `Mã đơn của bạn: ${saved.code}.`;
      document.getElementById('confirmation-trip').hidden = true;
      trackBooking(saved.code, saved.token);
    } else rememberTrip(null);
  } catch { rememberTrip(null); }
})();
