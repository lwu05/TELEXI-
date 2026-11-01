(() => {
  const form = document.getElementById('booking-form');
  const canvas = document.getElementById('map-canvas');
  const tiles = document.getElementById('map-tiles');
  const routeSvg = document.getElementById('map-route');
  const routeLine = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  routeLine.setAttribute('fill', 'none');
  routeLine.setAttribute('stroke', '#d2772f');
  routeLine.setAttribute('stroke-width', '5');
  routeLine.setAttribute('stroke-linecap', 'round');
  routeLine.setAttribute('stroke-linejoin', 'round');
  routeSvg.append(routeLine);
  const mapStatus = document.getElementById('map-status');
  const locationStatus = document.getElementById('location-status');
  const locationButton = document.getElementById('use-location');
  const fields = {
    pickup: document.getElementById('pickup-location'),
    dropoff: document.getElementById('dropoff-location')
  };
  const markers = {
    pickup: document.getElementById('pickup-marker'),
    dropoff: document.getElementById('dropoff-marker')
  };
  const suggestions = {
    pickup: document.getElementById('pickup-suggestions'),
    dropoff: document.getElementById('dropoff-suggestions')
  };
  const points = { pickup: null, dropoff: null };
  const searches = { pickup: null, dropoff: null };
  const timers = { pickup: null, dropoff: null };
  const locationRequests = { pickup: null, dropoff: null };
  const locationVersions = { pickup: 0, dropoff: 0 };
  const center = { lat: 15.1205, lng: 108.7923 };
  let zoom = 12;
  let activePoint = 'pickup';
  let geometry = [];
  let drawnGeometry = null;
  let drawnZoom = -1;
  let initialized = false;
  let mapEnabled = false;
  let gesture = null;
  let routeTimer = null;
  let routeRequest = null;
  let routeVersion = 0;
  let renderScheduled = false;

  const token = () => form.querySelector('input[name="__RequestVerificationToken"]').value;
  const validPoint = point => point && Number.isFinite(point.lat) && Number.isFinite(point.lng)
    && point.lat >= 7 && point.lat <= 24 && point.lng >= 102 && point.lng <= 118;

  async function mapPost(path, body, signal) {
    const controller = new AbortController();
    const abort = () => controller.abort();
    if (signal?.aborted) abort();
    else signal?.addEventListener('abort', abort, { once: true });
    const timeout = setTimeout(abort, 15000);
    try {
      const response = await fetch(`/api/maps/${path}`, {
        method: 'POST', credentials: 'same-origin', signal: controller.signal,
        headers: { 'Content-Type': 'application/json', RequestVerificationToken: token() },
        body: JSON.stringify(body)
      });
      if (!response.ok) throw new Error('Map service unavailable');
      return await response.json();
    } finally {
      clearTimeout(timeout);
      signal?.removeEventListener('abort', abort);
    }
  }

  function invalidateLocation(type) {
    locationRequests[type]?.abort();
    searches[type]?.abort();
    clearTimeout(timers[type]);
    suggestions[type].hidden = true;
    return ++locationVersions[type];
  }

  function project(point) {
    const size = 256 * 2 ** zoom;
    const latitude = Math.max(-85, Math.min(85, point.lat)) * Math.PI / 180;
    return {
      x: (point.lng + 180) / 360 * size,
      y: (1 - Math.log(Math.tan(latitude) + 1 / Math.cos(latitude)) / Math.PI) / 2 * size
    };
  }

  function unproject(pixel) {
    const size = 256 * 2 ** zoom;
    const n = Math.PI - 2 * Math.PI * pixel.y / size;
    return { lat: 180 / Math.PI * Math.atan(Math.sinh(n)), lng: pixel.x / size * 360 - 180 };
  }

  function screen(point) {
    const world = project(point);
    const origin = project(center);
    return { x: world.x - origin.x + canvas.clientWidth / 2, y: world.y - origin.y + canvas.clientHeight / 2 };
  }

  function pointAt(x, y) {
    const origin = project(center);
    return unproject({ x: origin.x + x - canvas.clientWidth / 2, y: origin.y + y - canvas.clientHeight / 2 });
  }

  function renderTiles() {
    if (!initialized || !mapEnabled) return;
    const origin = project(center);
    const left = origin.x - canvas.clientWidth / 2;
    const top = origin.y - canvas.clientHeight / 2;
    const count = 2 ** zoom;
    const existing = new Map([...tiles.children].map(image => [image.dataset.tile, image]));
    const visible = new Set();
    for (let x = Math.floor(left / 256); x <= Math.floor((left + canvas.clientWidth) / 256); x++) {
      for (let y = Math.floor(top / 256); y <= Math.floor((top + canvas.clientHeight) / 256); y++) {
        if (y < 0 || y >= count) continue;
        const key = `${zoom}/${((x % count) + count) % count}/${y}`;
        visible.add(key);
        let image = existing.get(key);
        if (!image) {
          image = document.createElement('img');
          image.dataset.tile = key;
          image.src = `https://tile.openstreetmap.org/${key}.png`;
          image.alt = '';
          image.loading = 'lazy';
          image.draggable = false;
          tiles.append(image);
        }
        image.style.left = `${x * 256 - left}px`;
        image.style.top = `${y * 256 - top}px`;
      }
    }
    for (const [key, image] of existing)
      if (!visible.has(key)) image.remove();
  }

  function renderOverlays() {
    for (const type of ['pickup', 'dropoff']) {
      markers[type].hidden = !points[type];
      if (points[type]) {
        const pixel = screen(points[type]);
        markers[type].style.left = `${pixel.x}px`;
        markers[type].style.top = `${pixel.y}px`;
      }
    }
    routeSvg.setAttribute('viewBox', `0 0 ${canvas.clientWidth} ${canvas.clientHeight}`);
    if (drawnGeometry !== geometry || drawnZoom !== zoom) {
      const path = geometry.map((point, index) => {
        const pixel = project(point);
        return `${index ? 'L' : 'M'}${pixel.x.toFixed(1)} ${pixel.y.toFixed(1)}`;
      }).join(' ');
      routeLine.setAttribute('d', path);
      drawnGeometry = geometry;
      drawnZoom = zoom;
    }
    const origin = project(center);
    routeLine.setAttribute('transform', `translate(${canvas.clientWidth / 2 - origin.x} ${canvas.clientHeight / 2 - origin.y})`);
  }

  function render() {
    if (renderScheduled) return;
    renderScheduled = true;
    requestAnimationFrame(() => {
      renderScheduled = false;
      renderTiles();
      renderOverlays();
    });
  }

  function decodePolyline(encoded) {
    if (!encoded || encoded.length > 200000) return [];
    const result = [];
    let index = 0, latitude = 0, longitude = 0;
    while (index < encoded.length && result.length < 20000) {
      const deltas = [];
      for (let coordinate = 0; coordinate < 2; coordinate++) {
        let shift = 0, value = 0, byte;
        do {
          if (index >= encoded.length || shift > 30) return [];
          byte = encoded.charCodeAt(index++) - 63;
          value |= (byte & 31) << shift;
          shift += 5;
        } while (byte >= 32);
        deltas.push(value & 1 ? ~(value >> 1) : value >> 1);
      }
      latitude += deltas[0]; longitude += deltas[1];
      result.push({ lat: latitude / 1e5, lng: longitude / 1e5 });
    }
    return result;
  }

  function fitRoute() {
    const locations = geometry.length ? geometry : [points.pickup, points.dropoff].filter(Boolean);
    if (locations.length < 2 || !initialized) return;
    zoom = 15;
    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
    for (const location of locations) {
      const pixel = project(location);
      minX = Math.min(minX, pixel.x); maxX = Math.max(maxX, pixel.x);
      minY = Math.min(minY, pixel.y); maxY = Math.max(maxY, pixel.y);
    }
    for (let candidate = 15; candidate >= 7; candidate--) {
      const scale = 2 ** (candidate - 15);
      if (((maxX - minX) * scale < canvas.clientWidth - 70
          && (maxY - minY) * scale < canvas.clientHeight - 70) || candidate === 7) {
        zoom = candidate;
        Object.assign(center, unproject({ x: (minX + maxX) / 2 * scale, y: (minY + maxY) / 2 * scale }));
        break;
      }
    }
    render();
  }

  function clearRoute() {
    window.telexiSchedule?.setDuration(null);
    clearTimeout(routeTimer);
    routeVersion++;
    routeRequest?.abort();
    geometry = [];
    document.getElementById('route-distance-label').textContent = form.elements.IsRoundTrip.checked
      ? 'Tổng quãng đường' : 'Quãng đường lượt đi';
    document.getElementById('route-distance').textContent = '—';
    const breakdown = document.getElementById('route-distance-breakdown');
    breakdown.textContent = '';
    breakdown.hidden = true;
    document.getElementById('route-duration').textContent = '—';
    updateEstimate(null, null);
    renderOverlays();
  }

  function updateEstimate(low, high) {
    const value = low != null && high != null
      ? `${new Intl.NumberFormat('vi-VN').format(low)}đ – ${new Intl.NumberFormat('vi-VN').format(high)}đ`
      : 'Liên hệ để báo giá';
    document.getElementById('route-estimate').textContent = value;
    const mobile = document.getElementById('mobile-estimate');
    if (mobile) mobile.textContent = value;
  }

  function routePayload() {
    const scheduled = form.elements.timeOption.value === 'scheduled';
    const selectedTime = scheduled && form.elements.PickupTime.value ? new Date(form.elements.PickupTime.value) : null;
    return {
      pickup: points.pickup, dropoff: points.dropoff,
      serviceType: form.elements.ServiceType.value,
      pickupTime: selectedTime && !Number.isNaN(selectedTime.getTime()) ? selectedTime.toISOString() : null,
      isRoundTrip: form.elements.IsRoundTrip.checked,
      isAirport: form.elements.IsAirport.checked,
      isStation: form.elements.IsStation.checked,
      pickupLocation: fields.pickup.value,
      dropoffLocation: fields.dropoff.value
    };
  }

  function refreshRoute() {
    clearTimeout(routeTimer);
    clearRoute();
    if (!mapEnabled || !points.pickup?.proof || !points.dropoff?.proof) return;
    const version = routeVersion;
    routeTimer = setTimeout(async () => {
      if (version !== routeVersion) return;
      routeRequest = new AbortController();
      mapStatus.textContent = 'Đang tìm tuyến đường...';
      try {
        const route = await mapPost('route', routePayload(), routeRequest.signal);
        if (version !== routeVersion) return;
        const km = value => new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 }).format(value);
        const breakdown = document.getElementById('route-distance-breakdown');
        if (form.elements.IsRoundTrip.checked) {
          breakdown.hidden = false;
          if (route.totalDistanceKm != null && route.returnDistanceKm != null) {
            document.getElementById('route-distance').textContent = `${km(route.totalDistanceKm)} km`;
            breakdown.textContent = `Đi ${km(route.distanceKm)} km + về ${km(route.returnDistanceKm)} km`;
          } else {
            document.getElementById('route-distance').textContent = 'Chưa đủ dữ liệu';
            breakdown.textContent = `Lượt đi ${km(route.distanceKm)} km; chưa tính được chiều về.`;
          }
        } else {
          document.getElementById('route-distance').textContent = `${km(route.distanceKm)} km`;
        }
        const hours = Math.floor(route.durationMinutes / 60);
        const minutes = route.durationMinutes % 60;
        document.getElementById('route-duration').textContent = hours
          ? `${hours} giờ${minutes ? ` ${minutes} phút` : ''}` : `${minutes} phút`;
        updateEstimate(route.quoteLow, route.quoteHigh);
        window.telexiSchedule?.setDuration(route.durationMinutes);
        geometry = decodePolyline(route.encodedPoints);
        fitRoute();
        mapStatus.textContent = form.elements.IsRoundTrip.checked && route.returnDistanceKm == null
          ? 'Chưa tính được tuyến chiều về. Bạn vẫn có thể gửi yêu cầu để tài xế xác nhận quãng đường và giá.'
          : route.quoteLow == null
          ? 'Đã có tuyến đường. Giá đang chờ cập nhật; Telexi sẽ báo qua điện thoại.'
          : 'Đã có tuyến đường và khoảng giá tham khảo.';
      } catch (error) {
        if (version === routeVersion && error.name !== 'AbortError') mapStatus.textContent = 'Không tải được tuyến. Bạn vẫn gửi địa chỉ gõ tay bình thường.';
      }
    }, 300);
  }

  async function reversePoint(type, point) {
    if (!validPoint(point)) return false;
    const version = invalidateLocation(type);
    locationRequests[type] = new AbortController();
    clearRoute();
    points[type] = point;
    fields[type].value = `Vị trí ${point.lat.toFixed(5)}, ${point.lng.toFixed(5)}`;
    renderOverlays();
    try {
      const location = await mapPost('reverse', point, locationRequests[type].signal);
      if (version !== locationVersions[type] || points[type] !== point) return null;
      points[type] = { lat: location.lat, lng: location.lng, proof: location.proof };
      fields[type].value = location.display;
      renderOverlays();
      refreshRoute();
      return true;
    } catch {
      if (version !== locationVersions[type]) return null;
      mapStatus.textContent = 'Chưa tra được tên địa chỉ; bạn có thể sửa ô địa chỉ rồi gửi.';
      refreshRoute();
      return false;
    }
  }

  function enableMap() {
    if (mapEnabled) return;
    mapEnabled = true;
    document.getElementById('enable-map').hidden = true;
    mapStatus.textContent = 'Chạm bản đồ để đặt điểm đón, hoặc gõ địa chỉ để xem gợi ý.';
    render();
  }

  async function selectSuggestion(type, suggestion) {
    const version = invalidateLocation(type);
    locationRequests[type] = new AbortController();
    points[type] = null;
    clearRoute();
    fields[type].value = suggestion.display;
    suggestions[type].hidden = true;
    suggestions[type].replaceChildren();
    try {
      const location = await mapPost('place', { refId: suggestion.refId }, locationRequests[type].signal);
      if (version !== locationVersions[type]) return;
      const point = { lat: location.lat, lng: location.lng, proof: location.proof };
      if (!validPoint(point)) throw new Error('Invalid point');
      points[type] = point;
      fields[type].value = location.display;
      enableMap();
      if (initialized && (!points.pickup || !points.dropoff)) Object.assign(center, point);
      render();
      refreshRoute();
    } catch {
      if (version !== locationVersions[type]) return;
      points[type] = null;
      clearRoute();
      mapStatus.textContent = 'Không lấy được tọa độ. Địa chỉ gõ tay vẫn gửi được.';
    }
  }

  function showSuggestions(type, items) {
    const list = suggestions[type];
    list.replaceChildren();
    for (const item of items) {
      const row = document.createElement('li');
      row.setAttribute('role', 'option');
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = item.display;
      button.addEventListener('click', () => selectSuggestion(type, item));
      row.append(button); list.append(row);
    }
    list.hidden = items.length === 0;
    if (items.length === 0) {
      locationStatus.textContent = 'Chưa có gợi ý. Bạn có thể nhập địa chỉ gõ tay.';
      mapStatus.textContent = locationStatus.textContent;
    }
  }

  for (const type of ['pickup', 'dropoff']) {
    fields[type].addEventListener('focus', () => { activePoint = type; });
    fields[type].addEventListener('input', () => {
      invalidateLocation(type);
      activePoint = type;
      points[type] = null;
      clearRoute();
      searches[type]?.abort();
      clearTimeout(timers[type]);
      suggestions[type].hidden = true;
      const text = fields[type].value.trim();
      if (text.length < 2) return;
      timers[type] = setTimeout(async () => {
        searches[type] = new AbortController();
        try {
          const items = await mapPost('search', { text, focusLat: center.lat, focusLng: center.lng }, searches[type].signal);
          if (fields[type].value.trim() === text) showSuggestions(type, items);
        } catch (error) {
          if (error.name !== 'AbortError') {
            locationStatus.textContent = 'Gợi ý địa chỉ đang bận. Bạn vẫn có thể gõ tay.';
            mapStatus.textContent = locationStatus.textContent;
          }
        }
      }, 180);
    });
    fields[type].addEventListener('focus', () => {
      if (!points[type] && fields[type].value.trim().length >= 2 && suggestions[type].hidden)
        fields[type].dispatchEvent(new Event('input'));
    });
  }

  document.addEventListener('click', event => {
    for (const type of ['pickup', 'dropoff'])
      if (!suggestions[type].contains(event.target) && event.target !== fields[type]) suggestions[type].hidden = true;
  });

  document.getElementById('swap-locations').addEventListener('click', () => {
    invalidateLocation('pickup'); invalidateLocation('dropoff');
    [fields.pickup.value, fields.dropoff.value] = [fields.dropoff.value, fields.pickup.value];
    [points.pickup, points.dropoff] = [points.dropoff, points.pickup];
    renderOverlays(); refreshRoute();
  });

  locationButton.addEventListener('click', () => {
    if (!window.isSecureContext) {
      locationStatus.textContent = location.protocol === 'https:'
        ? 'Chứng chỉ HTTPS chưa được trình duyệt tin cậy. Hãy tin cậy chứng chỉ rồi tải lại trang.'
        : 'Hãy mở trang bằng HTTPS với chứng chỉ hợp lệ để dùng định vị.';
      return;
    }
    if (!navigator.geolocation) {
      locationStatus.textContent = 'Trình duyệt không hỗ trợ định vị. Bạn có thể gõ điểm đón.';
      return;
    }
    locationButton.disabled = true;
    const version = invalidateLocation('pickup');
    locationStatus.textContent = 'Đang xin quyền truy cập vị trí...';
    navigator.geolocation.getCurrentPosition(async position => {
      locationButton.disabled = false;
      if (version !== locationVersions.pickup) return;
      const point = { lat: position.coords.latitude, lng: position.coords.longitude };
      if (!validPoint(point)) {
        locationStatus.textContent = 'Vị trí nằm ngoài khu vực hỗ trợ. Bạn có thể gõ điểm đón.';
        return;
      }
      enableMap();
      activePoint = 'pickup'; Object.assign(center, point); render();
      locationStatus.textContent = 'Đã lấy vị trí. Đang tìm địa chỉ gần bạn...';
      const resolved = await reversePoint('pickup', point);
      if (resolved === null) return;
      locationStatus.textContent = resolved
        ? 'Đã điền điểm đón theo vị trí hiện tại. Hãy kiểm tra lại địa chỉ.'
        : 'Đã lấy tọa độ nhưng chưa tìm được tên địa chỉ. Hãy kiểm tra và sửa điểm đón nếu cần.';
    }, error => {
      locationButton.disabled = false;
      if (version !== locationVersions.pickup) return;
      locationStatus.textContent = error.code === 1
        ? 'Trình duyệt đã chặn quyền vị trí. Hãy cho phép vị trí trong cài đặt trang rồi thử lại.'
        : error.code === 3
          ? 'Lấy vị trí quá lâu. Hãy thử lại hoặc gõ điểm đón.'
          : 'Thiết bị chưa xác định được vị trí. Hãy thử lại hoặc gõ điểm đón.';
    },
    { enableHighAccuracy: false, timeout: 9000, maximumAge: 60000 });
  });

  document.getElementById('zoom-in').addEventListener('click', () => { zoom = Math.min(18, zoom + 1); render(); });
  document.getElementById('zoom-out').addEventListener('click', () => { zoom = Math.max(7, zoom - 1); render(); });
  document.getElementById('expand-map').addEventListener('click', event => {
    const expanded = document.querySelector('.map-panel').classList.toggle('expanded');
    event.currentTarget.setAttribute('aria-expanded', expanded);
    event.currentTarget.textContent = expanded ? 'Thu gọn' : 'Mở rộng';
    render();
  });

  document.getElementById('enable-map').addEventListener('click', () => {
    enableMap();
    for (const type of ['pickup', 'dropoff'])
      if (fields[type].value.trim().length >= 2) fields[type].dispatchEvent(new Event('input'));
  });

  function localPosition(event) {
    const bounds = canvas.getBoundingClientRect();
    return { x: event.clientX - bounds.left, y: event.clientY - bounds.top };
  }

  canvas.addEventListener('pointerdown', event => {
    if (!mapEnabled) return;
    if (event.target.closest('.map-zoom, .map-attribution')) return;
    const marker = event.target.closest('.map-marker');
    const position = localPosition(event);
    gesture = { type: marker?.id === 'pickup-marker' ? 'pickup' : marker?.id === 'dropoff-marker' ? 'dropoff' : 'map',
      start: position, initialCenter: project(center), moved: false };
    canvas.setPointerCapture(event.pointerId);
  });
  canvas.addEventListener('pointermove', event => {
    if (!gesture) return;
    const position = localPosition(event);
    if (Math.hypot(position.x - gesture.start.x, position.y - gesture.start.y) > 5) gesture.moved = true;
    if (!gesture.moved) return;
    if (gesture.type === 'map') {
      Object.assign(center, unproject({ x: gesture.initialCenter.x + gesture.start.x - position.x,
        y: gesture.initialCenter.y + gesture.start.y - position.y }));
      render();
    } else {
      const point = pointAt(position.x, position.y);
      if (validPoint(point)) { points[gesture.type] = point; clearRoute(); renderOverlays(); }
    }
  });
  canvas.addEventListener('pointerup', event => {
    if (!gesture) return;
    const position = localPosition(event);
    if (gesture.type !== 'map' && gesture.moved) reversePoint(gesture.type, points[gesture.type]);
    else if (!gesture.moved) reversePoint(activePoint, pointAt(position.x, position.y));
    gesture = null;
  });
  canvas.addEventListener('keydown', event => {
    if (!mapEnabled) return;
    if (event.key === '+' || event.key === '=') { zoom = Math.min(18, zoom + 1); render(); }
    else if (event.key === '-') { zoom = Math.max(7, zoom - 1); render(); }
    else if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) {
      const offset = { x: event.key === 'ArrowLeft' ? -80 : event.key === 'ArrowRight' ? 80 : 0,
        y: event.key === 'ArrowUp' ? -80 : event.key === 'ArrowDown' ? 80 : 0 };
      Object.assign(center, pointAt(canvas.clientWidth / 2 + offset.x, canvas.clientHeight / 2 + offset.y));
      render();
    } else return;
    event.preventDefault();
  });

  const observer = new IntersectionObserver(entries => {
    if (!entries[0].isIntersecting) return;
    initialized = true; render(); observer.disconnect();
  }, { rootMargin: '200px' });
  observer.observe(canvas);
  new ResizeObserver(() => render()).observe(canvas);

  for (const name of ['ServiceType', 'timeOption', 'IsRoundTrip', 'IsAirport', 'IsStation'])
    form.querySelectorAll(`[name="${name}"]`).forEach(input => input.addEventListener('change', refreshRoute));
  form.elements.PickupTime.addEventListener('change', refreshRoute);

  window.telexiMap = {
    getPoints: () => ({ pickupPoint: points.pickup, dropoffPoint: points.dropoff }),
    reset: () => {
      invalidateLocation('pickup'); invalidateLocation('dropoff');
      points.pickup = null; points.dropoff = null; clearRoute(); renderOverlays();
    },
    refreshRoute
  };
})();
