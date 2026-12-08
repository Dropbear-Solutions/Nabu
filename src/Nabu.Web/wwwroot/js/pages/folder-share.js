// USR-05 and USR-06: the share dialog of a folder (Pages/Guides/_FolderDialogs.cshtml): people and teams with their
// access to the folder and everything in it, through access-editor.js. Every change is saved at once.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $dialog = $('#folder-share-dialog');
    if ($dialog.length === 0) {
      return;
    }

    const $error = $('#folder-share-error');
    const $status = $('#folder-share-status');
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

    const access = window.nabu.accessEditor({ prefix: 'folder-share', notify: notify, showError: showError, clearError: clearError });
    let shown = null;

    // data-ready marks a dialog that is loaded and fully shown (see share-dialog.js).
    $dialog.on('show.bs.modal', function () {
      clearError();
      $status.text('');
      $dialog.removeAttr('data-ready');
      shown = $.Deferred();
      $.when(access.open('/api/v1/folders/' + $dialog.data('folder-id') + '/access'), shown)
        .done(function () { $dialog.attr('data-ready', 'true'); })
        .fail(showError);
    }).on('shown.bs.modal', function () {
      shown.resolve();
    });
  });
})(jQuery);
