// AI-06 (ADR 0062): "Make a document with AI" in the library's bar for selected guides. The dialog asks for a page
// template and what the person wants; the server sends the guides' masked text to the workspace's AI and makes a draft
// page of the person's own from the answer, which opens in the page editor. It can take a while, so the dialog says so.
(function ($) {
  'use strict';

  const t = window.nabu.t;

  $(function () {
    const $dialog = $('#ai-document-dialog');
    if (!$dialog.length) {
      return;
    }

    const max = Number($dialog.data('max-guides')) || 10;
    const $error = $('#ai-document-error');
    const $working = $('#ai-document-working');
    const $submit = $('#ai-document-submit');
    let busy = false;

    // The guides ticked in the library, in the order they are listed: the document follows that order.
    function chosen() {
      return $('#library-results input.guide-select:checked').map(function () { return this.value; }).get();
    }

    function showError(message) {
      $error.text(message).prop('hidden', !message);
    }

    $dialog.on('show.bs.modal', function () {
      const count = chosen().length;
      showError('');
      $working.text('');
      $('#ai-document-count').text(count === 1
        ? t('The document will be made from the selected guide.')
        : t('The document will be made from the {0} selected guides.', window.nabu.formatNumber(count)));
      if (count > max) {
        showError(t('Choose at most {0} guides.', window.nabu.formatNumber(max)));
      }

      $submit.prop('disabled', count === 0 || count > max);
    });

    $dialog.on('hide.bs.modal', function (event) {
      // Closing while the AI writes would leave the person not knowing whether a page was made.
      if (busy) {
        event.preventDefault();
      }
    });

    $('#ai-document-form').on('submit', function (event) {
      event.preventDefault();
      const guideIds = chosen();
      if (busy || guideIds.length === 0 || guideIds.length > max) {
        return;
      }

      busy = true;
      showError('');
      $submit.prop('disabled', true);
      $dialog.find('[data-bs-dismiss="modal"]').prop('disabled', true);
      $working.text(t('The AI is writing the document. This can take a minute.'));
      window.nabu.api('POST', '/api/v1/ai/documents', {
        guideIds: guideIds,
        template: $('input[name="ai-document-template"]:checked').val() || null,
        instruction: $.trim($('#ai-document-instruction').val()) || null,
        folderId: null
      })
        .done(function (made) {
          $working.text(t('Done. Opening the draft page…'));
          window.location.assign(made.editUrl);
        })
        .fail(function (xhr) {
          busy = false;
          $working.text('');
          $submit.prop('disabled', false);
          $dialog.find('[data-bs-dismiss="modal"]').prop('disabled', false);
          const problem = xhr && xhr.responseJSON;
          showError(problem && problem.title ? problem.title : t('Something went wrong. Try again.'));
        });
    });
  });
})(jQuery);
