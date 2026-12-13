// EXP-01 to EXP-04 and EXP-09: the viewer's Export menu. Starts an export, shows how it is getting on (pushed over
// SignalR from /hubs/exports, and polled as well, so a missed or blocked push never leaves it hanging) and downloads
// the file as soon as it is ready. ADR 0074: the page viewer's menu too; data-url names the guide or the page.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  const $menu = $('#export-menu');
  if ($menu.length === 0) {
    return;
  }

  const itemId = String($menu.attr('data-item-id'));
  const base = $menu.attr('data-url') + '/exports';
  const $list = $('#export-list');
  const $announcer = $('#export-announcer');
  const names = { Pdf: t('PDF'), Word: t('Word'), Html: t('Web page'), Markdown: t('Markdown'), Native: t('Nabu guide file') };
  const exports = {};
  let connection = null;
  let connected = false;

  function problem(xhr) {
    const body = xhr && xhr.responseJSON;
    if (body && body.errors) {
      const first = Object.keys(body.errors).map(function (k) { return body.errors[k][0]; }).filter(Boolean)[0];
      if (first) {
        return first;
      }
    }

    if (body && body.title) {
      return body.title;
    }

    return xhr && xhr.status === 0 ? t('You seem to be offline. Try again.') : t('The export could not be started. Try again.');
  }

  function announce(text) {
    $announcer.text(text);
  }

  /** A row in the list of this page's exports. */
  function addRow(item) {
    const $row = $('<div class="export border rounded px-3 py-2 small"></div>').attr('data-export-id', item.id);
    const $head = $('<div class="d-flex align-items-center gap-2"></div>').appendTo($row);
    $('<i class="bi bi-hourglass-split text-body-secondary" aria-hidden="true"></i>').appendTo($head);
    $('<span class="export-label flex-grow-1"></span>').appendTo($head);
    $('<a class="btn btn-sm btn-outline-primary export-download" hidden><i class="bi bi-download me-1" aria-hidden="true"></i></a>')
      .append(document.createTextNode(t('Download')))
      .appendTo($head);
    $('<button type="button" class="btn-close export-dismiss"></button>').attr('aria-label', t('Dismiss')).appendTo($head);
    const $progress = $('<div class="progress export-progress mt-2" role="progressbar" aria-valuemin="0" aria-valuemax="100"></div>')
      .attr('aria-label', t('{0} export progress', names[item.format]))
      .appendTo($row);
    $('<div class="progress-bar progress-bar-striped progress-bar-animated"></div>').appendTo($progress);
    $list.prop('hidden', false).prepend($row);
    exports[item.id] = { $row: $row, done: false, downloaded: false, timer: null };
  }

  function render(item) {
    const entry = exports[item.id];
    if (!entry || entry.done) {
      return;
    }

    const name = names[item.format] || t('Export');
    const $label = entry.$row.find('.export-label');
    const $icon = entry.$row.find('.bi').first();
    const $progress = entry.$row.find('.export-progress');
    const percent = Math.max(0, Math.min(100, item.progress || 0));
    $progress.attr('aria-valuenow', percent).find('.progress-bar').css('width', percent + '%');

    if (item.status === 'Succeeded') {
      entry.done = true;
      clearTimeout(entry.timer);
      $icon.attr('class', 'bi bi-check-circle-fill text-success');
      $label.text(t('{0} ready: {1}', name, item.fileName));
      $progress.prop('hidden', true);
      const $download = entry.$row.find('.export-download').attr('href', item.downloadUrl).attr('download', item.fileName).prop('hidden', false);
      entry.$row.attr('data-status', 'Succeeded');
      announce(t('{0} is ready and downloading.', name));
      if (!entry.downloaded) {
        entry.downloaded = true;
        $download[0].click();
      }
    } else if (item.status === 'Failed') {
      entry.done = true;
      clearTimeout(entry.timer);
      $icon.attr('class', 'bi bi-exclamation-triangle-fill text-danger');
      $label.text(item.failureReason ? t('{0} export failed. {1}', name, item.failureReason) : t('{0} export failed. Try again.', name));
      $progress.prop('hidden', true);
      entry.$row.addClass('border-danger').attr('data-status', 'Failed');
      announce(t('{0} export failed.', name));
    } else {
      $label.text(item.status === 'Queued' ? t('Preparing the {0}…', name) : t('Creating the {0}… {1}%', name, percent));
      entry.$row.attr('data-status', item.status);
    }
  }

  /** Polls until the export is done: often without a live connection, now and then with one, in case a push is missed. */
  function poll(id) {
    const entry = exports[id];
    if (!entry || entry.done) {
      return;
    }

    entry.timer = setTimeout(function () {
      $.ajax({ url: base + '/' + id, dataType: 'json', cache: false })
        .done(render)
        .always(function () { poll(id); });
    }, connected ? 5000 : 1000);
  }

  function connect() {
    if (connection || !window.signalR) {
      return;
    }

    connection = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/exports')
      .withAutomaticReconnect()
      .configureLogging(signalR.LogLevel.None)
      .build();
    connection.on('exportUpdated', function (item) {
      if (item && String(item.pageId || item.guideId) === itemId) {
        render(item);
      }
    });
    connection.onreconnecting(function () { connected = false; });
    connection.onreconnected(function () { connected = true; });
    connection.onclose(function () { connected = false; });
    connection.start().then(function () { connected = true; }, function () { connected = false; });
  }

  $menu.on('click', '[data-export-format]', function () {
    const $item = $(this);
    const format = $item.data('export-format');
    connect();
    $item.prop('disabled', true);
    window.nabu.api('POST', base, { format: format })
      .done(function (item) {
        addRow(item);
        render(item);
        poll(item.id);
        announce(names[item.format] ? t('Creating the {0}.', names[item.format]) : t('Creating the export.'));
      })
      .fail(function (xhr) {
        window.nabu.toast(problem(xhr), { variant: 'danger' });
      })
      .always(function () { $item.prop('disabled', false); });
  });

  $list.on('click', '.export-dismiss', function () {
    const $row = $(this).closest('.export');
    const entry = exports[$row.attr('data-export-id')];
    if (entry) {
      entry.done = true;
      clearTimeout(entry.timer);
    }

    $row.remove();
    $list.prop('hidden', $list.children().length === 0);
  });
})(jQuery);
