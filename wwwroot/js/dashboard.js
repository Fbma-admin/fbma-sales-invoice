(() => {
  const toggle = document.querySelector('.nav-toggle');
  const nav = document.querySelector('.main-nav');
  toggle?.addEventListener('click', () => { const open = nav.classList.toggle('open'); toggle.setAttribute('aria-expanded', String(open)); });
  const table = document.querySelector('#sales-table');
  if (table && !table.querySelector('.server-empty')) {
    const body = table.tBodies[0], rows = [...body.rows], count = document.querySelector('#sales-count');
    const previous = document.querySelector('#prev-page'), next = document.querySelector('#next-page'), pageLabel = document.querySelector('#page-label');
    const pageSize = 15; let page = 1, sortColumn = -1, sortDirection = 1;
    const render = () => { rows.forEach(row => row.hidden = true); const pages = Math.max(1, Math.ceil(rows.length / pageSize)); page = Math.min(Math.max(1, page), pages); rows.slice((page - 1) * pageSize, page * pageSize).forEach(row => row.hidden = false); count.textContent = `${rows.length} transaction${rows.length === 1 ? '' : 's'}`; pageLabel.textContent = `Page ${page} of ${pages}`; previous.disabled = page <= 1; next.disabled = page >= pages; };
    previous?.addEventListener('click', () => { page--; render(); }); next?.addEventListener('click', () => { page++; render(); });
    table.querySelectorAll('th[data-column]').forEach(header => header.addEventListener('click', () => { const column = Number(header.dataset.column); sortDirection = sortColumn === column ? -sortDirection : 1; sortColumn = column; const numeric = header.dataset.type === 'number'; rows.sort((left, right) => { const a = left.cells[column].dataset.sort || left.cells[column].textContent.trim(), b = right.cells[column].dataset.sort || right.cells[column].textContent.trim(); return (numeric ? Number(a) - Number(b) : a.localeCompare(b, undefined, { numeric: true })) * sortDirection; }); rows.forEach(row => body.appendChild(row)); page = 1; render(); })); render();
  }
  const drawer = document.querySelector('#transaction-drawer'), backdrop = document.querySelector('#details-backdrop'), content = document.querySelector('#drawer-content');
  const escapeHtml = value => String(value ?? '').replace(/[&<>'"]/g, character => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', "'": '&#39;', '"': '&quot;' })[character]);
  const money = value => Number(value).toLocaleString('en-AE', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const dateTime = value => value ? new Intl.DateTimeFormat('en-AE', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'Asia/Dubai' }).format(new Date(value)) : 'Not available';
  const detail = (label, value, full = false) => `<div class="detail${full ? ' full' : ''}"><span>${label}</span><strong>${escapeHtml(value ?? 'Not available')}</strong></div>`;
  const closeDrawer = () => { drawer?.classList.remove('open'); drawer?.setAttribute('aria-hidden', 'true'); if (backdrop) backdrop.hidden = true; document.body.classList.remove('drawer-open'); };
  document.querySelector('#close-drawer')?.addEventListener('click', closeDrawer); backdrop?.addEventListener('click', closeDrawer); document.addEventListener('keydown', event => { if (event.key === 'Escape') closeDrawer(); });
  document.addEventListener('click', async event => {
    const button = event.target.closest('.details-button'); if (!button || !drawer || !content || !backdrop) return;
    backdrop.hidden = false; drawer.classList.add('open'); drawer.setAttribute('aria-hidden', 'false'); document.body.classList.add('drawer-open'); content.innerHTML = '<div class="drawer-loading">Loading transaction…</div>';
    try {
      const response = await fetch(`/api/sales/${encodeURIComponent(button.dataset.transactionId)}`, { headers: { Accept: 'application/json' } }); if (!response.ok) throw new Error('Transaction details could not be loaded.'); const item = await response.json(); const booking = item.bookingDate ? new Date(item.bookingDate) : null;
      content.innerHTML = `<div class="detail-grid">${detail('Transaction ID', item.transactionId)}${detail('Payment Status', item.paymentStatus)}${detail('Order ID', item.orderId)}${detail('Receipt Number', item.invoiceNumber)}${detail('Customer Name', item.customerName, true)}${detail('Customer Email', item.customerEmail, true)}${detail('Contact Number', item.customerPhone)}${detail('Facility / Activity', item.activity)}${detail('Booking Date', booking ? new Intl.DateTimeFormat('en-AE', { dateStyle: 'medium', timeZone: 'Asia/Dubai' }).format(booking) : null)}${detail('Booking Time', booking ? new Intl.DateTimeFormat('en-AE', { timeStyle: 'short', timeZone: 'Asia/Dubai' }).format(booking) : null)}${detail('Quantity', item.quantity)}${detail('Subtotal', `${money(item.subtotal)} ${item.currency}`)}${detail('VAT', `${money(item.vat)} ${item.currency}`)}${detail('Total Paid Amount', `${money(item.totalPaid)} ${item.currency}`)}${detail('Payment Method', item.paymentMethod)}${detail('Gateway Reference', item.paymentGatewayReference)}${detail('Transaction Date & Time', dateTime(item.transactionDate), true)}</div><div class="drawer-actions"><a class="button primary" href="${escapeHtml(item.invoiceUrl)}?inline=true" target="_blank" rel="noopener">View Receipt</a><a class="button secondary" href="${escapeHtml(item.invoiceUrl)}" download>Download Receipt PDF</a></div>`;
    } catch (error) { content.innerHTML = `<div class="drawer-error"><strong>Unable to load transaction</strong><p>${escapeHtml(error.message)}</p></div>`; }
  });
})();
