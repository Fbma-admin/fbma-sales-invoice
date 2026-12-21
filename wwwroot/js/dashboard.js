(() => {
  const toggle = document.querySelector('.nav-toggle');
  const nav = document.querySelector('.main-nav');
  toggle?.addEventListener('click', () => {
    const open = nav.classList.toggle('open');
    toggle.setAttribute('aria-expanded', String(open));
  });

  const table = document.querySelector('#sales-table');
  if (!table || table.querySelector('.server-empty')) return;
  const body = table.tBodies[0];
  const rows = [...body.rows];
  const search = document.querySelector('#sales-search');
  const count = document.querySelector('#sales-count');
  const previous = document.querySelector('#prev-page');
  const next = document.querySelector('#next-page');
  const pageLabel = document.querySelector('#page-label');
  const pageSize = 15;
  let page = 1;
  let filtered = [...rows];
  let sortColumn = -1;
  let sortDirection = 1;

  function render() {
    rows.forEach(row => row.hidden = true);
    const pages = Math.max(1, Math.ceil(filtered.length / pageSize));
    page = Math.min(page, pages);
    filtered.slice((page - 1) * pageSize, page * pageSize).forEach(row => row.hidden = false);
    count.textContent = `${filtered.length} transaction${filtered.length === 1 ? '' : 's'}`;
    pageLabel.textContent = `Page ${page} of ${pages}`;
    previous.disabled = page <= 1;
    next.disabled = page >= pages;
  }

  search?.addEventListener('input', () => {
    const query = search.value.trim().toLowerCase();
    filtered = rows.filter(row => (row.dataset.search || '').includes(query));
    page = 1;
    render();
  });
  previous?.addEventListener('click', () => { page -= 1; render(); });
  next?.addEventListener('click', () => { page += 1; render(); });
  table.querySelectorAll('th[data-column]').forEach(header => header.addEventListener('click', () => {
    const column = Number(header.dataset.column);
    sortDirection = sortColumn === column ? -sortDirection : 1;
    sortColumn = column;
    const numeric = header.dataset.type === 'number';
    filtered.sort((left, right) => {
      const a = left.cells[column].dataset.sort || left.cells[column].textContent.trim();
      const b = right.cells[column].dataset.sort || right.cells[column].textContent.trim();
      return (numeric ? Number(a) - Number(b) : a.localeCompare(b, undefined, { numeric: true })) * sortDirection;
    });
    filtered.forEach(row => body.appendChild(row));
    page = 1;
    render();
  }));
  render();
})();
