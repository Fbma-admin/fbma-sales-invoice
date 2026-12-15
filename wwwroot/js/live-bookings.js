(() => {
  const pollInterval = 15000;
  const maxRetryDelay = 120000;
  const dubaiTimeZone = 'Asia/Dubai';
  const state = {
    rows: [],
    sort: 'bookedOn',
    direction: -1,
    page: 1,
    pageSize: 25,
    total: 0,
    failures: 0,
    loaded: false,
    inFlight: false,
    pendingRefresh: false,
    timer: null,
    quickRange: 'all',
    dataSignature: ''
  };
  const byId = id => document.getElementById(id);
  const html = value => String(value ?? '').replace(/[&<>"']/g, character => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  }[character]));
  const dubaiDateParts = new Intl.DateTimeFormat('en-CA', {
    timeZone: dubaiTimeZone, year: 'numeric', month: '2-digit', day: '2-digit'
  });

  function dateKey(value) {
    const raw = String(value ?? '');
    const dateOnly = raw.match(/^(\d{4}-\d{2}-\d{2})/);
    if (dateOnly && !/(?:Z|[+-]\d{2}:\d{2})$/i.test(raw)) return dateOnly[1];
    if (!raw) return '';
    const parsed = new Date(raw);
    if (Number.isNaN(parsed.getTime())) return '';
    const parts = Object.fromEntries(dubaiDateParts.formatToParts(parsed)
      .filter(part => part.type !== 'literal').map(part => [part.type, part.value]));
    return parts.year && parts.month && parts.day ? `${parts.year}-${parts.month}-${parts.day}` : '';
  }

  function parseDubaiInstant(value) {
    const raw = String(value ?? '');
    if (!raw) return NaN;
    if (/^\d{4}-\d{2}-\d{2}$/.test(raw)) return Date.parse(`${raw}T00:00:00+04:00`);
    if (/^\d{4}-\d{2}-\d{2}T.*(?:Z|[+-]\d{2}:\d{2})$/i.test(raw)) return Date.parse(raw);
    if (/^\d{4}-\d{2}-\d{2}T/.test(raw)) return Date.parse(`${raw}+04:00`);
    return Date.parse(raw);
  }

  function formatDubaiDate(value) {
    const key = dateKey(value);
    if (!key) return '—';
    const [year, month, day] = key.split('-').map(Number);
    return new Intl.DateTimeFormat('en-GB', {
      timeZone: 'UTC', day: '2-digit', month: 'short', year: 'numeric'
    }).format(new Date(Date.UTC(year, month - 1, day)));
  }

  function formatDubaiDateTime(value) {
    const timestamp = parseDubaiInstant(value);
    return Number.isNaN(timestamp) ? '—' : new Intl.DateTimeFormat('en-GB', {
      timeZone: dubaiTimeZone, day: '2-digit', month: 'short', year: 'numeric',
      hour: 'numeric', minute: '2-digit', hour12: true
    }).format(new Date(timestamp));
  }

  function formatTime(value) {
    const raw = String(value ?? '').trim();
    if (!raw) return '—';
    return raw.replace(/\b(\d{1,2}):(\d{2})(?::\d{2})?\s*(AM|PM)?\b/gi, (match, hourText, minute, suffix) => {
      let hour = Number(hourText);
      if (suffix) {
        const isPm = suffix.toUpperCase() === 'PM';
        hour = hour % 12 + (isPm ? 12 : 0);
      }
      const period = hour >= 12 ? 'PM' : 'AM';
      return `${hour % 12 || 12}:${minute} ${period}`;
    }).replace(/\s*-\s*/g, ' – ');
  }

  function currentDubaiDate() {
    const parts = Object.fromEntries(dubaiDateParts.formatToParts(new Date())
      .filter(part => part.type !== 'literal').map(part => [part.type, part.value]));
    return `${parts.year}-${parts.month}-${parts.day}`;
  }

  function setQuickRange(range) {
    state.quickRange = range;
    const today = currentDubaiDate();
    let from = '';
    let to = '';
    if (range === 'today') from = to = today;
    if (range === 'tomorrow') {
      const tomorrow = new Date(`${today}T00:00:00Z`);
      tomorrow.setUTCDate(tomorrow.getUTCDate() + 1);
      from = to = tomorrow.toISOString().slice(0, 10);
    }
    if (range === 'week' || range === 'month') {
      const date = new Date(`${today}T00:00:00Z`);
      if (range === 'week') {
        const mondayOffset = (date.getUTCDay() + 6) % 7;
        date.setUTCDate(date.getUTCDate() - mondayOffset);
        from = date.toISOString().slice(0, 10);
        date.setUTCDate(date.getUTCDate() + 6);
      } else {
        date.setUTCDate(1);
        from = date.toISOString().slice(0, 10);
        date.setUTCMonth(date.getUTCMonth() + 1, 0);
      }
      to = date.toISOString().slice(0, 10);
    }
    byId('from-date').value = from;
    byId('to-date').value = to;
    updateQuickButtons();
    state.page = 1;
    updateExportLink();
    refresh();
  }

  function updateQuickButtons() {
    document.querySelectorAll('[data-range]').forEach(button => {
      button.classList.toggle('active', button.dataset.range === state.quickRange);
    });
  }

  function updateFacilityOptions(facilities) {
    const select = byId('facility');
    const selected = select.value;
    select.innerHTML = '<option value="">All facilities</option>' +
      facilities.map(facility => `<option value="${html(facility)}">${html(facility)}</option>`).join('');
    if (selected && !facilities.includes(selected)) {
      select.insertAdjacentHTML('beforeend', `<option value="${html(selected)}">${html(selected)}</option>`);
    }
    select.value = selected;
  }

  function updateOptionalColumns(hasReference, hasStatus, statuses) {
    byId('reference-filter').hidden = !hasReference;
    byId('reference-heading').hidden = !hasReference;
    if (!hasReference) byId('reference').value = '';
    byId('status-filter').hidden = !hasStatus;
    byId('status-heading').hidden = !hasStatus;
    if (!hasStatus) byId('status').value = '';
    const select = byId('status');
    const selected = select.value;
    select.innerHTML = '<option value="">All statuses</option>' +
      statuses.map(status => `<option value="${html(status)}">${html(status)}</option>`).join('');
    select.value = selected;
  }

  function updateSummary(summary) {
    byId('total-count').textContent = Number(summary.totalBookings).toLocaleString();
    byId('today-count').textContent = Number(summary.todaysBookings).toLocaleString();
    byId('paid-count').textContent = Number(summary.paidFacilityBookings).toLocaleString();
    byId('community-count').textContent = Number(summary.communityHubBookings).toLocaleString();
  }

  function listQuery() {
    const query = new URLSearchParams({
      page: String(state.page),
      pageSize: String(state.pageSize),
      sort: state.sort,
      direction: state.direction === 1 ? 'asc' : 'desc'
    });
    const filters = {
      search: byId('search').value.trim(),
      reference: byId('reference').value.trim(),
      from: byId('from-date').value,
      to: byId('to-date').value,
      facility: byId('facility').value,
      bookingType: byId('booking-type').value,
      status: byId('status').value
    };
    Object.entries(filters).forEach(([key, value]) => {
      if (value) query.set(key, value);
    });
    return query.toString();
  }

  function updateExportLink() {
    const query = new URLSearchParams();
    const values = {
      search: byId('search').value.trim(),
      reference: byId('reference').value.trim(),
      from: byId('from-date').value,
      to: byId('to-date').value,
      facility: byId('facility').value,
      bookingType: byId('booking-type').value,
      status: byId('status').value
    };
    Object.entries(values).forEach(([key, value]) => {
      if (value) query.set(key, value);
    });
    const queryString = query.toString();
    byId('export').href = `/live-bookings/export.xlsx${queryString ? `?${queryString}` : ''}`;
  }

  function render() {
    const pageRows = state.rows;
    const pageCount = Math.max(1, Math.ceil(state.total / state.pageSize));
    state.page = Math.min(state.page, pageCount);
    const hasReference = !byId('reference-heading').hidden;
    const hasStatus = !byId('status-heading').hidden;
    const colSpan = 6 + Number(hasReference) + Number(hasStatus);

    if (pageRows.length) {
      byId('rows').innerHTML = pageRows.map(row => `<tr>
        <td class="customer" dir="auto">${html(row.customerName || '—')}</td>
        <td>${html(row.facility || '—')}</td>
        <td><span class="tag">${html(row.bookingType || '—')}</span></td>
        <td>${formatDubaiDate(row.bookingDate)}</td>
        <td>${html(formatTime(row.bookingTime))}</td>
        <td>${formatDubaiDateTime(row.bookedOn)}</td>
        ${hasReference ? `<td>${html(row.bookingReference || '—')}</td>` : ''}
        ${hasStatus ? `<td>${html(row.bookingStatus || '—')}</td>` : ''}
      </tr>`).join('');
    } else {
      byId('rows').innerHTML = `<tr><td class="empty" colspan="${colSpan}">${state.loaded
        ? 'No bookings match these filters. Try changing or clearing the filters.'
        : 'Booking data is unavailable. Use Refresh to try again.'}</td></tr>`;
    }

    const first = state.total ? (state.page - 1) * state.pageSize + 1 : 0;
    const last = Math.min((state.page - 1) * state.pageSize + pageRows.length, state.total);
    byId('record-count').textContent = `Showing ${first}–${last} of ${state.total.toLocaleString()} matching bookings`;
    byId('page-label').textContent = `Page ${state.page} of ${pageCount}`;
    byId('previous').disabled = state.page <= 1;
    byId('next').disabled = state.page >= pageCount;
    document.querySelectorAll('th [data-sort], th button[data-sort]').forEach(button => {
      const isActive = button.dataset.sort === state.sort;
      const indicator = button.querySelector('span');
      if (indicator) indicator.textContent = isActive ? (state.direction === 1 ? '↑' : '↓') : '';
      button.setAttribute('aria-sort', isActive ? (state.direction === 1 ? 'ascending' : 'descending') : 'none');
    });
    updateExportLink();
  }

  function setConnectionState(connected, message) {
    const indicator = byId('live-indicator');
    const warning = byId('connection-warning');
    indicator.classList.toggle('offline', !connected);
    indicator.classList.remove('pending');
    indicator.textContent = connected ? 'Live' : 'Offline';
    warning.classList.toggle('visible', !connected);
    warning.textContent = connected ? '' : message;
    if (connected) {
      byId('updated').textContent = `Last successful sync: ${formatDubaiDateTime(new Date().toISOString())} GST`;
    }
  }

  function scheduleRefresh(delay) {
    clearTimeout(state.timer);
    state.timer = setTimeout(() => refresh(), delay);
  }

  async function refresh(manual = false) {
    if (state.inFlight) {
      state.pendingRefresh = true;
      return;
    }
    clearTimeout(state.timer);
    state.inFlight = true;
    const requestQuery = listQuery();
    const button = byId('refresh');
    button.disabled = true;
    try {
      const response = await fetch(`/api/live-bookings?${requestQuery}`, {
        headers: { Accept: 'application/json' },
        cache: 'no-store'
      });
      if (!response.ok) throw new Error(`Booking API returned ${response.status}`);
      const result = await response.json();
      if (!Array.isArray(result.data) || !result.summary) throw new Error('Booking API returned an invalid response.');

      if (requestQuery !== listQuery()) {
        state.pendingRefresh = true;
        return;
      }
      const signature = JSON.stringify(result);
      const changed = signature !== state.dataSignature;
      state.rows = result.data;
      state.total = Number(result.total);
      state.page = Number(result.page);
      state.pageSize = Number(result.pageSize);
      state.loaded = true;
      state.failures = 0;
      updateSummary(result.summary);
      if (changed) {
        state.dataSignature = signature;
        updateFacilityOptions(result.facilities ?? []);
        updateOptionalColumns(result.hasReference, result.hasStatus, result.statuses ?? []);
        render();
      }
      setConnectionState(true);
      if (requestQuery !== listQuery()) state.pendingRefresh = true;
    } catch (error) {
      state.failures += 1;
      const message = 'Live booking data is temporarily unavailable. The last successfully loaded bookings are still displayed; reconnecting automatically.';
      setConnectionState(false, message);
      if (!state.loaded) render();
      console.warn('Live booking synchronization failed.', error);
    } finally {
      state.inFlight = false;
      button.disabled = false;
      if (state.pendingRefresh) {
        state.pendingRefresh = false;
        scheduleRefresh(0);
        return;
      }
      const retryDelay = state.failures
        ? Math.min(pollInterval * (2 ** Math.min(state.failures, 3)), maxRetryDelay)
        : pollInterval;
      scheduleRefresh(manual && !state.failures ? pollInterval : retryDelay);
    }
  }

  function filtersChanged(resetPage = true) {
    if (resetPage) state.page = 1;
    updateExportLink();
    refresh();
  }

  let searchTimer;
  ['search', 'reference'].forEach(id => byId(id).addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => filtersChanged(), 250);
  }));
  ['from-date', 'to-date', 'facility', 'booking-type', 'status'].forEach(id => {
    byId(id).addEventListener('change', () => {
      state.quickRange = '';
      updateQuickButtons();
      filtersChanged();
    });
  });
  document.querySelectorAll('[data-range]').forEach(button => {
    button.addEventListener('click', () => setQuickRange(button.dataset.range));
  });
  document.querySelectorAll('th button[data-sort]').forEach(button => button.addEventListener('click', () => {
    const key = button.dataset.sort;
    state.direction = state.sort === key ? -state.direction : (key === 'bookedOn' ? -1 : 1);
    state.sort = key;
    filtersChanged(false);
  }));
  byId('page-size').addEventListener('change', event => {
    state.pageSize = Number(event.target.value);
    state.page = 1;
    refresh();
  });
  byId('previous').addEventListener('click', () => {
    state.page = Math.max(1, state.page - 1);
    refresh();
  });
  byId('next').addEventListener('click', () => {
    state.page += 1;
    refresh();
  });
  byId('clear-filters').addEventListener('click', () => {
    byId('search').value = '';
    byId('reference').value = '';
    byId('from-date').value = '';
    byId('to-date').value = '';
    byId('facility').value = '';
    byId('booking-type').value = '';
    byId('status').value = '';
    setQuickRange('all');
  });
  byId('refresh').addEventListener('click', () => refresh(true));
  updateQuickButtons();
  render();
  refresh();
})();
