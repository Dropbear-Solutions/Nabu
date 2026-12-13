// ADM-10: "Send test email" queues a message, then polls its job status until it is sent or fails.
// BRD-02 (ADR 0061): the colour picker and the colour's text field show the same colour; the text field is saved.
// BRD-01 (ADR 0075): while a colour is chosen, the server says whether text in it reads on white, and the page warns.
(function ($) {
  'use strict';

  window.nabu = window.nabu || {};
  const t = window.nabu.t;

  $(function () {
    const $picker = $('#brand-colour-picker');
    const $text = $('#brand-colour');
    const $contrast = $('#brand-colour-contrast');
    let checking = null;
    let checked = String($text.val()).trim();

    // The warning comes from the server, which works out the contrast with the same code as the app's colours.
    function checkContrast() {
      window.clearTimeout(checking);
      checking = window.setTimeout(function () {
        const colour = String($text.val()).trim();
        if (colour === checked) {
          return;
        }

        checked = colour;
        $.getJSON('?handler=Contrast', { colour: colour }).done(function (result) {
          if (colour !== checked) {
            return;
          }

          $contrast.empty();
          if (result.warning) {
            $('<div class="alert alert-warning py-2 px-3 mt-2 mb-0 small"></div>')
              .append('<i class="bi bi-exclamation-triangle me-1" aria-hidden="true"></i>')
              .append($('<span></span>').text(result.warning))
              .appendTo($contrast);
          }
        }).fail(function () {
          // Asked again at the next change; the colour can be saved either way.
          if (colour === checked) {
            checked = null;
          }
        });
      }, 250);
    }

    $picker.on('input change', function () {
      $text.val(String($picker.val()));
      checkContrast();
    });
    $text.on('input', function () {
      const match = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(String($text.val()).trim());
      if (match) {
        const hex = match[1].length === 3 ? match[1].replace(/./g, '$&$&') : match[1];
        $picker.val('#' + hex.toLowerCase());
      }

      checkContrast();
    });
  });

  $(function () {
    const $form = $('#test-email-form');
    const $status = $('#test-email-status');
    const $button = $form.find('button[type="submit"]');

    function poll(token, attempt) {
      $.getJSON('?handler=TestEmailStatus', { token: token })
        .done(function (result) {
          if (result.status === 'sent') {
            $status.removeClass('text-danger').addClass('text-success').text(t('Sent. Check your inbox.'));
            $button.prop('disabled', false);
          } else if (result.status === 'failed') {
            $status.removeClass('text-success').addClass('text-danger').text(result.error ? t('Failed: {0}', result.error) : t('Failed: unknown error'));
            $button.prop('disabled', false);
          } else {
            $status.text(result.status === 'retrying'
              ? (result.error ? t('Retrying… Last error: {0}', result.error) : t('Retrying… Last error: unknown'))
              : (result.status === 'sending' ? t('Sending…') : t('Queued…')));
            if (attempt < 60) {
              window.setTimeout(function () { poll(token, attempt + 1); }, 2000);
            } else {
              $status.text(t('Still waiting. The background worker may be busy; check the server log.'));
              $button.prop('disabled', false);
            }
          }
        })
        .fail(function () {
          $status.addClass('text-danger').text(t('Could not read the status.'));
          $button.prop('disabled', false);
        });
    }

    $form.on('submit', function (event) {
      event.preventDefault();
      $button.prop('disabled', true);
      $status.removeClass('text-danger text-success').text(t('Queuing…'));
      $.ajax({
        method: 'POST',
        url: '?handler=TestEmail',
        headers: { RequestVerificationToken: window.nabu.antiforgeryToken() },
        dataType: 'json'
      }).done(function (result) {
        $status.text(t('Queued for {0}…', result.to));
        poll(result.token, 0);
      }).fail(function (xhr) {
        $status.addClass('text-danger').text(xhr.status === 429 ? t('Too many test emails. Wait a few minutes.') : t('Could not queue the test email.'));
        $button.prop('disabled', false);
      });
    });
  });
})(jQuery);
