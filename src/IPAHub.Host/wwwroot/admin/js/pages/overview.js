/* Admin overview (spec §13): measured CPU/RAM/disk, source counts, publication age, queue lag. Null means not measured. */
(function (IH, $) {
  'use strict';
  var h = IH.h;

  function tile(opts) {
    var value = opts.value;
    var tileEl = h('article', { 'class': 'ih-tile' + (opts.alert ? ' ih-tile-alert' : ''), 'aria-label': opts.label },
      h('p', { 'class': 'ih-tile-label' }, IH.icon(opts.icon), h('span', { text: opts.label })),
      h('p', { 'class': 'ih-tile-value' }, IH.isBlank(value) ? IH.none('Not measured') : value),
      opts.meter || null,
      opts.sub ? h('p', { 'class': 'ih-tile-sub' }, opts.sub) : null);
    if (opts.href) tileEl.appendChild(h('a', { href: opts.href, 'class': 'small', text: opts.linkText || 'Open' }));
    return tileEl;
  }

  function ratio(used, total, label) {
    if (IH.isBlank(used) || IH.isBlank(total) || Number(total) <= 0) return null;
    return h('meter', { min: '0', max: String(total), value: String(used), 'aria-label': label, title: Math.round(100 * used / total) + ' %' });
  }

  function render(o, tilesHost, statusHost) {
    var C = IH.C;
    var memSub = IH.isBlank(o.memoryUsedBytes) || IH.isBlank(o.memoryLimitBytes) ? null
      : ['of ', IH.bytesText(o.memoryLimitBytes), ' limit'];
    var diskUsed = IH.isBlank(o.diskFreeBytes) || IH.isBlank(o.diskTotalBytes) ? null : o.diskTotalBytes - o.diskFreeBytes;
    var tiles = [
      tile({ icon: 'Cpu', label: 'CPU', value: IH.isBlank(o.cpuPercent) ? null : IH.fmtPercent(o.cpuPercent),
        meter: IH.isBlank(o.cpuPercent) ? null : h('meter', { min: '0', max: '100', value: String(o.cpuPercent), 'aria-label': 'CPU usage' }) }),
      tile({ icon: 'MemoryStick', label: 'Memory used', value: IH.isBlank(o.memoryUsedBytes) ? null : IH.fmtBytes(o.memoryUsedBytes),
        meter: ratio(o.memoryUsedBytes, o.memoryLimitBytes, 'Memory used of limit'), sub: memSub }),
      tile({ icon: 'HardDrive', label: 'Disk free', value: IH.isBlank(o.diskFreeBytes) ? null : IH.fmtBytes(o.diskFreeBytes),
        meter: diskUsed === null ? null : ratio(diskUsed, o.diskTotalBytes, 'Disk used of total'),
        sub: IH.isBlank(o.diskTotalBytes) ? null : ['of ', IH.bytesText(o.diskTotalBytes), ' total'] }),
      tile({ icon: 'Package', label: 'Publication age', value: IH.isBlank(o.publicationAgeSeconds) ? null : IH.fmtDuration(o.publicationAgeSeconds),
        sub: IH.isBlank(o.publicationAgeSeconds) ? 'No current publication' : 'since the current publication', href: '/admin/publications.html', linkText: 'Publications' }),
      tile({ icon: 'ListChecks', label: 'Queue depth', value: IH.fmtNumber(o.queueDepth), sub: 'jobs due now', href: '/admin/jobs.html?state=Pending', linkText: 'Jobs' }),
      tile({ icon: 'Hourglass', label: 'Oldest due job', value: IH.isBlank(o.oldestDueJobSeconds) ? null : IH.fmtDuration(o.oldestDueJobSeconds), sub: 'queue lag' }),
      tile({ icon: 'Skull', label: 'Dead jobs', value: IH.fmtNumber(o.deadJobs), alert: o.deadJobs > 0, href: '/admin/jobs.html?state=Dead', linkText: 'Review dead jobs' }),
      tile({ icon: 'Database', label: 'Sources', value: IH.fmtNumber(o.sourcesTotal), href: '/admin/sources.html', linkText: 'Sources' }),
      tile({ icon: 'Radar', label: 'Candidates pending', value: IH.fmtNumber(o.candidatesPending), alert: o.candidatesPending > 0, href: '/admin/discovery.html', linkText: 'Discovery queue' }),
      tile({ icon: 'Flag', label: 'Open reports', value: IH.fmtNumber(o.reportsOpen), alert: o.reportsOpen > 0, href: '/admin/reports.html', linkText: 'Reports' }),
      tile({ icon: 'Siren', label: 'Open incidents', value: IH.fmtNumber(o.incidentsOpen), alert: o.incidentsOpen > 0, href: '/admin/incidents.html', linkText: 'Incidents' })
    ];
    IH.replace(tilesHost, h('div', { 'class': 'ih-tiles' }, tiles));

    var byStatus = o.sourcesByStatus || {};
    var keys = Object.keys(byStatus);
    keys.sort(function (a, b) {
      var ia = C.sourceStatuses.indexOf(a); var ib = C.sourceStatuses.indexOf(b);
      return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib);
    });
    if (!keys.length) { IH.replace(statusHost, IH.emptyNode('No sources yet.')); return; }
    IH.replace(statusHost, IH.dataTable({
      caption: 'Sources by status',
      compact: true,
      columns: [
        { header: 'Status', rowHeader: true, render: function (k) { return IH.badge(k); } },
        { header: 'Sources', className: 'ih-num', render: function (k) { return IH.fmtNumber(byStatus[k]); } },
        { header: '', className: 'ih-col-actions', headerNode: h('span', { 'class': 'visually-hidden', text: 'Link' }),
          render: function (k) { return h('a', { href: '/admin/sources.html?status=' + encodeURIComponent(k), text: 'Show', 'aria-label': 'Show ' + IH.humanize(k) + ' sources' }); } }
      ],
      rows: keys
    }));
  }

  IH.page({
    id: 'overview',
    policy: 'read',
    init: function () {
      var tilesHost = IH.byId('overview-tiles');
      var statusHost = IH.byId('overview-status');
      function load() {
        IH.replace(tilesHost, IH.loadingNode('Loading measurements…'));
        IH.clear(statusHost);
        IH.api('GET', '/admin/overview').then(function (o) { render(o, tilesHost, statusHost); }, function (err) {
          IH.replace(tilesHost, IH.errorNode(err, load));
        });
      }
      $('#btn-refresh').on('click', load);
      load();
    }
  });
})(window.IH, window.jQuery);
