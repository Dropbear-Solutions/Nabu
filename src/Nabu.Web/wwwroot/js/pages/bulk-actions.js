// LIB-09: bulk actions in the library. Ticking guides shows a bar of what can be done with them; an action asks for
// what it needs in a dialog, then runs on the server as a job, guide by guide, with each guide's permission checked
// again (ADR 0032). Its progress arrives over SignalR from /hubs/bulk-actions, and is polled as well, so a missed or
// blocked push never leaves it hanging. The result lists the guides that were skipped, and why.
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const base = '/api/v1/bulk-actions';

  $(function () {
    const $bar = $('#bulk-bar');
    const $results = $('#library-results');
    if (!$bar.length || !$results.length) {
      return;
    }

    const selected = new Set();
    const $dialog = $('#bulk-dialog');
    const $error = $('#bulk-error');
    const $progress = $('#bulk-progress');
    let action = null;
    let tracked = null;
    let connection = null;
    let connected = false;
    let pollTimer = null;
    let searchTimer = null;

    // ------------------------------------------------------------ selection

    // ADR 0074: pages are selected with guides; the request sends them apart.
    const pages = new Set();

    function boxes() {
      return $results.find('input.guide-select');
    }

    function pageBoxes() {
      return $results.find('input.page-select');
    }

    function count() {
      return selected.size + pages.size;
    }

    function update() {
      // Only guides and pages still on the page stay selected after the results change.
      const visible = new Set(boxes().map(function () { return this.value; }).get());
      Array.from(selected).forEach(function (id) {
        if (!visible.has(id)) {
          selected.delete(id);
        }
      });
      const visiblePages = new Set(pageBoxes().map(function () { return this.value; }).get());
      Array.from(pages).forEach(function (id) {
        if (!visiblePages.has(id)) {
          pages.delete(id);
        }
      });
      boxes().each(function () { this.checked = selected.has(this.value); });
      pageBoxes().each(function () { this.checked = pages.has(this.value); });
      let text;
      if (pages.size === 0) {
        text = selected.size === 1 ? t('1 guide selected') : t('{0} guides selected', window.nabu.formatNumber(selected.size));
      } else if (selected.size === 0) {
        text = pages.size === 1 ? t('1 page selected') : t('{0} pages selected', window.nabu.formatNumber(pages.size));
      } else {
        text = t('{0} items selected', window.nabu.formatNumber(count()));
      }

      $('#bulk-count').text(text);
      $bar.prop('hidden', count() === 0);
    }

    $results.on('change', 'input.guide-select', function () {
      if (this.checked) {
        selected.add(this.value);
      } else {
        selected.delete(this.value);
      }

      update();
    });

    $results.on('change', 'input.page-select', function () {
      if (this.checked) {
        pages.add(this.value);
      } else {
        pages.delete(this.value);
      }

      update();
    });

    $(document).on('nabu:library-updated', update);

    $('#bulk-select-page').on('click', function () {
      boxes().each(function () { selected.add(this.value); });
      pageBoxes().each(function () { pages.add(this.value); });
      update();
    });

    $('#bulk-clear').on('click', function () {
      selected.clear();
      pages.clear();
      update();
    });

    // ------------------------------------------------------------ the dialog

    function findPeople() {
      const q = $.trim($('#bulk-person-search').val());
      window.nabu.api('GET', '/api/v1/share-candidates?q=' + encodeURIComponent(q)).done(function (people) {
        const $list = $('#bulk-people').empty();
        if (!people.length) {
          $('<p class="small text-body-secondary mb-0"></p>').text(t('Nobody found.')).appendTo($list);
          return;
        }

        people.forEach(function (person, index) {
          const id = 'bulk-person-' + index;
          const $option = $('<div class="form-check"></div>').appendTo($list);
          $('<input class="form-check-input" type="radio" name="bulk-person">').attr('id', id).val(person.userId).attr('data-max', person.maxPermission).appendTo($option);
          $('<label class="form-check-label"></label>').attr('for', id).text(t('{0} ({1})', person.displayName, person.email)).appendTo($option);
        });
      });
    }

    $('#bulk-person-search').on('input', function () {
      window.clearTimeout(searchTimer);
      searchTimer = window.setTimeout(findPeople, 250);
    });

    $bar.on('click', '[data-bulk-action]', function () {
      action = $(this).data('bulk-action');
      const titles = {
        move: t('Move guides'),
        tag: t('Tag guides'),
        share: t('Share guides'),
        export: t('Export guides'),
        delete: t('Move guides to the trash')
      };
      $('#bulk-dialog-title').text(titles[action]);
      $dialog.find('[data-bulk-field]').each(function () {
        $(this).prop('hidden', $(this).data('bulk-field') !== action);
      });
      $('#bulk-delete-question').text(pages.size === 0 && selected.size === 1
        ? t('Move the selected guide to the trash? It can be restored from the trash.')
        : pages.size === 0
          ? t('Move the {0} selected guides to the trash? They can be restored from the trash.', window.nabu.formatNumber(selected.size))
          : t('Move the {0} selected items to the trash? They can be restored from the trash.', window.nabu.formatNumber(count())));
      $('#bulk-submit')
        .text(action === 'delete' ? t('Move to trash') : t('Start'))
        .toggleClass('btn-danger', action === 'delete')
        .toggleClass('btn-primary', action !== 'delete');
      $error.text('');
      if (action === 'share') {
        findPeople();
      }

      bootstrap.Modal.getOrCreateInstance($dialog[0]).show();
    });

    $('#bulk-form').on('submit', function (event) {
      event.preventDefault();
      const request = { action: action, guideIds: Array.from(selected), pageIds: Array.from(pages) };
      if (action === 'move') {
        request.folderId = $('#bulk-folder').val();
      } else if (action === 'tag') {
        request.tag = $.trim($('#bulk-tag').val());
      } else if (action === 'share') {
        request.userId = $('input[name="bulk-person"]:checked').val() || null;
        const permission = $('input[name="bulk-share"]:checked').val();
        if (permission) {
          request.permission = permission;
        } else {
          request.action = 'unshare';
        }
      } else if (action === 'export') {
        request.format = $('#bulk-format').val();
      }

      $('#bulk-submit').prop('disabled', true);
      window.nabu.api('POST', base, request)
        .done(function (status) {
          bootstrap.Modal.getInstance($dialog[0]).hide();
          selected.clear();
          pages.clear();
          update();
          track(status);
        })
        .fail(function (xhr) {
          const problem = xhr && xhr.responseJSON;
          $error.text(problem && problem.title ? problem.title : t('Something went wrong. Try again.'));
        })
        .always(function () { $('#bulk-submit').prop('disabled', false); });
    });

    // ------------------------------------------------------------ progress

    function working(kind) {
      switch (String(kind).toLowerCase()) {
        case 'move': return t('Moving guides…');
        case 'tag': return t('Tagging guides…');
        case 'share': return t('Sharing guides…');
        case 'unshare': return t('Stopping sharing…');
        case 'export': return t('Exporting guides…');
        default: return t('Moving guides to the trash…');
      }
    }

    function finished(status) {
      if (status.status === 'Failed') {
        return t('The bulk action stopped before the end.');
      }

      switch (String(status.action).toLowerCase()) {
        case 'move': return t('Guides moved.');
        case 'tag': return t('Tag added.');
        case 'share': return t('Guides shared.');
        case 'unshare': return t('Sharing stopped.');
        case 'export': return t('Export ready.');
        default: return t('Guides moved to the trash.');
      }
    }

    function render(status) {
      if (!tracked || status.id !== tracked) {
        return;
      }

      const done = status.status === 'Completed' || status.status === 'Failed';
      const percent = status.total ? Math.round(100 * status.processed / status.total) : 0;
      $progress.prop('hidden', false).attr('data-status', status.status);
      $('#bulk-progress-title').text(done ? finished(status) : working(status.action));
      $('#bulk-progress-bar').attr('aria-valuenow', percent).prop('hidden', done)
        .find('.progress-bar').css('width', percent + '%');
      $('#bulk-progress-status').text(done
        ? t('{0} done, {1} skipped.', window.nabu.formatNumber(status.done), window.nabu.formatNumber(status.skipped))
        : t('{0} of {1} guides', window.nabu.formatNumber(status.processed), window.nabu.formatNumber(status.total)));
      $('#bulk-progress-close').prop('hidden', !done);

      if (!done) {
        return;
      }

      stopPolling();
      tracked = null;
      if (status.downloadUrl) {
        $('#bulk-download').attr('href', status.downloadUrl).prop('hidden', false);
      }

      const $skipped = $('#bulk-skipped');
      const $list = $('#bulk-skipped-list').empty();
      (status.skippedGuides || []).forEach(function (guide) {
        $('<li></li>').text(t('{0}: {1}', guide.title || t('A guide you cannot see'), guide.reason)).appendTo($list);
      });
      $('#bulk-skipped-summary').text(t('Why guides were skipped'));
      $skipped.prop('hidden', $list.children().length === 0);

      if (window.nabu.library && String(status.action).toLowerCase() !== 'export') {
        window.nabu.library.refresh();
      }
    }

    /** Asks for the full status, with the report once it has finished. */
    function refresh(id) {
      return $.ajax({ url: base + '/' + id, dataType: 'json', cache: false }).done(function (status) {
        const done = status.status === 'Completed' || status.status === 'Failed';
        if (!done || status.skippedGuides) {
          render(status);
        }
      });
    }

    function stopPolling() {
      window.clearTimeout(pollTimer);
      pollTimer = null;
    }

    /** Polls until it is done: often without a live connection, now and then with one, in case a push is missed. */
    function poll(id) {
      stopPolling();
      pollTimer = window.setTimeout(function () {
        refresh(id).always(function () {
          if (tracked === id) {
            poll(id);
          }
        });
      }, connected ? 5000 : 1000);
    }

    function connect() {
      if (connection || !window.signalR) {
        return;
      }

      connection = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/bulk-actions')
        .withAutomaticReconnect()
        .configureLogging(signalR.LogLevel.None)
        .build();
      connection.on('bulkActionUpdated', function (status) {
        if (!status || status.id !== tracked) {
          return;
        }

        // The push carries no report: once it has finished, the full status brings it.
        if (status.status === 'Completed' || status.status === 'Failed') {
          refresh(status.id);
        } else {
          render(status);
        }
      });
      connection.onreconnecting(function () { connected = false; });
      connection.onreconnected(function () { connected = true; });
      connection.onclose(function () { connected = false; });
      connection.start().then(function () { connected = true; }, function () { connected = false; });
    }

    function track(status) {
      tracked = status.id;
      $('#bulk-download').prop('hidden', true).removeAttr('href');
      $('#bulk-skipped').prop('hidden', true);
      connect();
      render(status);
      poll(status.id);
    }

    $('#bulk-progress-close').on('click', function () {
      $progress.prop('hidden', true);
    });

    // A bulk action started before this page was opened (or before a reload) carries on here.
    $.ajax({ url: base, dataType: 'json', cache: false }).done(function (actions) {
      const running = (actions || []).filter(function (a) { return a.status === 'Queued' || a.status === 'Running'; })[0];
      if (running && !tracked) {
        track(running);
      }
    });

    update();
  });
})(jQuery);
