// USR-05 and USR-06: the share dialog of a folder (Pages/Guides/_FolderDialogs.cshtml) and, ADR 0074, of a page
// (Pages/Pages/Viewer.cshtml): people and teams with their access to the item, through access-editor.js. Every change
// is saved at once.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  /** Wires one share dialog: its element IDs start with prefix, and url is the item's /access address. */
  function wire($dialog, prefix, url) {
    const $error = $('#' + prefix + '-error');
    const $status = $('#' + prefix + '-status');
    let statusTimer = null;

    function showError(xhr) {
      const problem = xhr && xhr.responseJSON;
      const first = problem && problem.errors
        ? Object.keys(problem.errors).map(function (key) { return problem.errors[key][0]; }).filter(Boolean)[0]
        : null;
      $error.text(first || (problem && problem.title) || (xhr && xhr.status === 0 ? t('You seem to be offline. Try again.') : t('Something went wrong. Try again.')))
        .prop('hidden', false);
    }

    function clearError() {
      $error.prop('hidden', true).text('');
    }

    // Feedback stays inside the dialog: toasts sit beneath open dialogs (site.css).
    function notify(text) {
      clearTimeout(statusTimer);
      $status.text(text);
      statusTimer = setTimeout(function () { $status.text(''); }, 5000);
    }

    const access = window.nabu.accessEditor({ prefix: prefix, notify: notify, showError: showError, clearError: clearError });
    let shown = null;

    // data-ready marks a dialog that is loaded and fully shown (see share-dialog.js).
    $dialog.on('show.bs.modal', function () {
      clearError();
      $status.text('');
      $dialog.removeAttr('data-ready');
      shown = $.Deferred();
      $.when(access.open(url), shown)
        .done(function () { $dialog.attr('data-ready', 'true'); })
        .fail(showError);
    }).on('shown.bs.modal', function () {
      shown.resolve();
    });
  }

  $(function () {
    const $folder = $('#folder-share-dialog');
    if ($folder.length) {
      wire($folder, 'folder-share', '/api/v1/folders/' + $folder.data('folder-id') + '/access');
    }

    const $page = $('#page-share-dialog');
    if ($page.length) {
      wire($page, 'page-share', '/api/v1/pages/' + $page.data('page-id') + '/access');
    }
  });
})(jQuery);
