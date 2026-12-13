// EXP-10 (ADR 0090): "Import from Scribe" in the library. The chosen PDF or Word file is sent to the guide import API,
// which reads it, checks its screenshots and makes the guide; the new guide then opens in the editor. When some
// screenshots could not be read, the dialog says so first and offers to open the guide.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $dialog = $('#import-guide-dialog');
    const $form = $('#import-guide-form');
    if (!$dialog.length || !$form.length) {
      return;
    }

    const $file = $('#import-guide-file');
    const $status = $('#import-guide-status');
    const $error = $('#import-guide-error');
    const $warning = $('#import-guide-warning');
    const $submit = $('#import-guide-submit');
    const $cancel = $('#import-guide-cancel');
    const $open = $('#import-guide-open');
    const maxBytes = Number($form.data('max-bytes')) || 0;
    const maxMegabytes = $form.data('max-megabytes');
    let busy = false;
    let imported = false;

    function setBusy(on) {
      busy = on;
      $form.attr('aria-busy', on ? 'true' : null);
      $submit.prop('disabled', on);
      $file.prop('disabled', on);
      $cancel.prop('disabled', on);
      $dialog.find('.btn-close').prop('disabled', on);
      $status.toggleClass('d-none', !on);
      $status.find('[data-status-text]').text(on ? t('Importing… A long guide can take a minute.') : '');
    }

    function showError(message) {
      $error.text(message).removeClass('d-none');
      $file.attr('aria-invalid', 'true').trigger('focus');
    }

    function problemText(xhr) {
      const problem = xhr && xhr.responseJSON;
      if (problem && problem.title) {
        return problem.title;
      }

      if (xhr && xhr.status === 413) {
        return t('The file is too large: import a file of at most {0} MB.', maxMegabytes);
      }

      if (xhr && xhr.status === 429) {
        return t('Too many uploads in a short time. Wait a minute and try again.');
      }

      return t('The file could not be imported. Check your connection and try again.');
    }

    function reset() {
      $form[0].reset();
      $file.removeAttr('aria-invalid');
      $error.addClass('d-none').text('');
      $warning.addClass('d-none').text('');
      $open.addClass('d-none').removeAttr('href');
      $submit.removeClass('d-none');
      setBusy(false);
    }

    // The import goes on on the server whatever happens here, so the dialog stays open until it answers.
    $dialog.on('hide.bs.modal', function (event) {
      if (busy) {
        event.preventDefault();
      }
    });
    $dialog.on('hidden.bs.modal', function () {
      // A guide imported with screenshots missing, and not opened: the library shows it.
      if (imported) {
        window.location.reload();
        return;
      }

      reset();
    });
    $file.on('change', function () {
      $file.removeAttr('aria-invalid');
      $error.addClass('d-none').text('');
    });

    $form.on('submit', function (event) {
      event.preventDefault();
      if (busy) {
        return;
      }

      const file = $file[0].files && $file[0].files[0];
      $error.addClass('d-none').text('');
      if (!file) {
        showError(t('Choose a PDF or Word file exported from Scribe.'));
        return;
      }

      if (maxBytes > 0 && file.size > maxBytes) {
        showError(t('The file is too large: import a file of at most {0} MB.', maxMegabytes));
        return;
      }

      const body = new FormData();
      body.append('file', file, file.name);
      const folder = $form.data('folder-id');
      if (folder) {
        body.append('folderId', folder);
      }

      setBusy(true);
      window.nabu.api('POST', '/api/v1/guides/import', body)
        .done(function (result) {
          if (!result.screenshotsNotImported) {
            window.location.assign(result.editorPath);
            return;
          }

          imported = true;
          setBusy(false);
          $file.prop('disabled', true);
          $submit.addClass('d-none');
          $warning.text(result.screenshotsNotImported === 1
            ? t('The guide was imported, but 1 screenshot could not be read: its step has none. You can add it in the editor.')
            : t('The guide was imported, but {0} screenshots could not be read: their steps have none. You can add them in the editor.', result.screenshotsNotImported))
            .removeClass('d-none');
          $open.attr('href', result.editorPath).removeClass('d-none').trigger('focus');
        })
        .fail(function (xhr) {
          setBusy(false);
          showError(problemText(xhr));
        });
    });
  });
})(jQuery);
