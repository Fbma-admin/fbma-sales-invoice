(() => {
  const state = { rows: [], sort: 'bookingDate', direction: 1 };
  const byId = id => document.getElementById(id);
  const html = value => String(value ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
  const date = value => new Intl.DateTimeFormat('en-GB', { day:'2-digit', month:'short', year:'numeric' }).format(new Date(value));
  const dateTime = value => new Intl.DateTimeFormat('en-GB', { day:'2-digit', month:'short', year:'numeric', hour:'2-digit', minute:'2-digit' }).format(new Date(value));

  function render() {
    const search = byId('search').value.trim().toLowerCase();
    const day = byId('booking-date').value;
    const facility = byId('facility').value;
    const type = byId('booking-type').value;
    const rows = state.rows.filter(x =>
      (!search || x.customerName.toLowerCase().includes(search)) &&
      (!day || x.bookingDate.slice(0, 10) === day) &&
      (!facility || x.facility === facility) && (!type || x.bookingType === type))
      .sort((a, b) => String(a[state.sort] ?? '').localeCompare(String(b[state.sort] ?? '')) * state.direction);
    byId('rows').innerHTML = rows.length ? rows.map(x => `<tr><td>${html(x.customerName)}</td><td>${html(x.facility)}</td><td>${html(x.bookingType)}</td><td>${date(x.bookingDate)}</td><td>${html(x.bookingTime)}</td><td>${dateTime(x.bookedOn)}</td></tr>`).join('') : '<tr><td class="empty" colspan="6">No confirmed bookings match these filters.</td></tr>';
  }

  async function refresh() {
    const button = byId('refresh'); button.disabled = true;
    try {
      const response = await fetch('/api/live-bookings', { headers: { Accept: 'application/json' }, cache: 'no-store' });
      if (!response.ok) throw new Error();
      const result = await response.json();
      state.rows = result.data ?? [];
      const selected = byId('facility').value;
      const facilities = [...new Set(state.rows.map(x => x.facility))].sort();
      byId('facility').innerHTML = '<option value="">All facilities</option>' + facilities.map(x => `<option${x === selected ? ' selected' : ''}>${html(x)}</option>`).join('');
      byId('updated').className = 'statusline';
      byId('updated').textContent = `Last Updated: ${dateTime(result.generatedAt ?? new Date())}`;
      render();
    } catch {
      byId('updated').className = 'statusline error';
      byId('updated').textContent = 'Live booking data is temporarily unavailable. The previous results remain displayed.';
    } finally { button.disabled = false; }
  }

  ['search','booking-date','facility','booking-type'].forEach(id => byId(id).addEventListener('input', render));
  document.querySelectorAll('th[data-sort]').forEach(th => th.addEventListener('click', () => {
    const key = th.dataset.sort; state.direction = state.sort === key ? -state.direction : 1; state.sort = key; render();
  }));
  byId('refresh').addEventListener('click', refresh);
  refresh(); setInterval(refresh, 30000);
})();
