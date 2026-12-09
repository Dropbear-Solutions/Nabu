// EDT-12 for pages (ADR 0074): the page's versions in the editor's History panel, as for guides: the list, newest
// first, keeping the page as it is under a name, and restoring a version (the page as it was is kept first, and the
// editor reloads to show the restored page).
(function ($) {
  'use strict';

  const t = window.nabu.t;
  const $panel = $('#page-history-panel');
  if ($panel.length === 0) {
    return;
  }

  const base = $panel.attr('data-url');
  const $list = $('#page-version-list');
  const $error = $('#page-history-error');
  const $status = $('#page-history-status');

  function number(value) {
    return window.nabu.formatNumber(value);
  }

  function label(version) {
    if (version.name) {
      return version.name;
    }

    switch (version.kind) {
      case 'Published':
        return t('Published');
      case 'Review':
        return t('Sent for review');
      case 'BeforeRestore':
        return t('Before restoring version {0}', number(version.restoredNumber));
      case 'Restored':
        return t('Restored version {0}', number(version.restoredNumber));
      default:
        return t('Kept automatically');
    }
  }

  function showError(xhr) {
    const body = (xhr && xhr.responseJSON) || {};
    $error.text(body.title || t('Something went wrong. Try again.')).prop('hidden', false);
  }

  function flush() {
    const editor = window.nabu.pageEditor;
    return editor ? Promise.resolve(editor.flush()) : Promise.resolve();
  }

  function render(versions) {
    $list.empty();
    $('#page-history-empty').prop('hidden', versions.length > 0);
    versions.forEach(function (version) {
      const $item = $('<li class="list-group-item d-flex flex-wrap align-items-center gap-2 page-version"></li>').attr('data-number', version.number);
      const $text = $('<div class="flex-grow-1 min-w-0"></div>').appendTo($item);
      $('<div class="fw-semibold text-break"></div>').text(label(version)).appendTo($text);
      const by = version.authorName ? ' · ' + version.authorName : '';
      $('<div class="small text-body-secondary"></div>')
        .text(window.nabu.formatDateTime(version.createdUtc) + by + ' · ' + (version.stepCount === 1 ? t('1 block') : t('{0} blocks', number(version.stepCount))))
        .appendTo($text);
      $('<button type="button" class="btn btn-sm btn-outline-secondary" data-action="restore"></button>')
        .text(t('Restore'))
        .attr('aria-label', t('Restore version {0}', number(version.number)))
        .appendTo($item);
      $list.append($item);
    });
  }

  function load() {
    $error.prop('hidden', true);
    return window.nabu.api('GET', base).then(render, showError);
  }

  $panel.on('show.bs.offcanvas', function () {
    flush().then(load);
  });

  $('#save-page-version').on('submit', function (e) {
    e.preventDefault();
    const $name = $('#page-version-name');
    const name = ($name.val() || '').trim();
    if (!name) {
      $name.trigger('focus');
      return;
    }

    flush().then(function () {
      return window.nabu.api('POST', base, { name: name });
    }).then(function () {
      $name.val('');
      $status.text(t('Version saved.'));
      return load();
    }, showError);
  });

  $list.on('click', '[data-action="restore"]', function () {
    const versionNumber = $(this).closest('.page-version').attr('data-number');
    if (!window.confirm(t('Restore version {0}? The page as it is now is kept as a version first.', number(Number(versionNumber))))) {
      return;
    }

    flush().then(function () {
      return window.nabu.api('POST', base + '/' + versionNumber + '/restore');
    }).then(function () {
      window.location.reload();
    }, showError);
  });
})(jQuery);
